using IptvDesktop.Services;

namespace IptvDesktop.Tests.Recording;

public class TsPtsProbeTests
{
    private static byte[] BuildPesPacket(long pts)
    {
        var pkt = new byte[188];
        pkt[0] = 0x47;
        pkt[1] = 0x40;
        pkt[2] = 0x11;
        pkt[3] = 0x10; // adaptation only not set, payload starts at 4
        pkt[4] = 0x00;
        pkt[5] = 0x00;
        pkt[6] = 0x01;
        pkt[7] = 0xe0; // video stream id
        pkt[8] = 0x00;
        pkt[9] = 0x00;
        pkt[10] = 0x80; // flags1
        pkt[11] = 0x80; // PTS only
        pkt[12] = 0x05; // header data length
        pkt[13] = (byte)(((pts >> 30) & 0x07) << 1 | 0x01);
        pkt[14] = (byte)((pts >> 22) & 0xff);
        pkt[15] = (byte)((((pts >> 15) & 0x7f) << 1) | 0x01);
        pkt[16] = (byte)((pts >> 7) & 0xff);
        pkt[17] = (byte)((((pts >> 0) & 0x7f) << 1) | 0x01);
        return pkt;
    }

    [Fact]
    public void TryReadPesPts_Parses33BitValue()
    {
        const long pts = 1234567890L; // 必须小于 2^33
        var parsed = TsPtsProbe.TryReadPesPts(BuildPesPacket(pts));
        Assert.Equal(pts, parsed);
    }

    [Fact]
    public void ReadRange_UsesLastPtsInTailWindow_NotFirst()
    {
        // 修复 P0-5：尾窗必须取最后一个 PTS，不能用 ScanForward 拿尾窗开头的旧值
        var dir = Path.Combine(Path.GetTempPath(), "iptv-pts-range-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "seg.ts");
            var packets = Enumerable.Range(0, 20)
                .Select(i => BuildPesPacket(90_000L * i))
                .SelectMany(p => p)
                .ToArray();
            File.WriteAllBytes(path, packets);

            var range = TsPtsProbe.ReadRange(path);
            Assert.NotNull(range);
            Assert.Equal(0, range!.Value.Start);
            Assert.Equal(90_000L * 19, range.Value.End); // 不是 90_000L（尾窗第一个）
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void ReadRange_WithWrapAround_KeepsRawValues()
    {
        // 修复 P0-5：last < first 时不能钳成 first，否则回绕永远不触发
        var dir = Path.Combine(Path.GetTempPath(), "iptv-pts-wrap-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "seg.ts");
            const long max33 = 1L << 33;
            var first = max33 - 90_000L * 5; // 回绕前 5 秒
            var last = 90_000L * 5;          // 回绕后 5 秒 → 差值正好 10 秒
            const int expectedMs = 10_000;
            // ReadRange 要求至少 4 个包；前两个用 first，后两个用回绕后的 last
            var packets = BuildPesPacket(first).Concat(BuildPesPacket(first))
                .Concat(BuildPesPacket(last)).Concat(BuildPesPacket(last)).ToArray();
            File.WriteAllBytes(path, packets);

            var range = TsPtsProbe.ReadRange(path);
            Assert.NotNull(range);
            Assert.Equal(first, range!.Value.Start);
            Assert.Equal(last, range.Value.End); // 原样保留，不 Math.Max 钳制

            var (ms, source) = TsPtsProbe.ComputeVideoDurationMs(range.Value.Start, range.Value.End, expectedMs, 0);
            Assert.Equal("TS", source);
            Assert.Equal(expectedMs, ms);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void ComputeVideoDurationMs_NormalPts_UsesTs()
    {
        var (ms, source) = TsPtsProbe.ComputeVideoDurationMs(1_000_000, 1_000_000 + 90 * 60_000, 60_000, 0);
        Assert.Equal(60_000, ms);
        Assert.Equal("TS", source);
    }

    [Fact]
    public void ComputeVideoDurationMs_33BitWrapAround_Handled()
    {
        const long max33 = 1L << 33;
        var start = max33 - 90 * 5_000; // 5 秒前
        var end = 90 * 1_000;           // 已回绕
        var (ms, source) = TsPtsProbe.ComputeVideoDurationMs(start, end, 5_000, 0);
        Assert.Equal(6_000, ms); // 回绕后差值 6 秒（含跨过 0 的 1 秒），在墙钟容差内
        Assert.Equal("TS", source);
    }

    [Fact]
    public void ComputeVideoDurationMs_ShortClipWithGopSkew_NotFalselyRejected()
    {
        // 用户备忘：短片段 wall=2000ms、真实 pts=3200ms，15 秒保底缓冲下不应回退
        var (ms, source) = TsPtsProbe.ComputeVideoDurationMs(0, 90 * 3_200, 2_000, 0);
        Assert.Equal(3_200, ms);
        Assert.Equal("TS", source);
    }

    [Fact]
    public void ComputeVideoDurationMs_HugeOutlier_FallsBackToWall()
    {
        var (ms, source) = TsPtsProbe.ComputeVideoDurationMs(0, 90L * 3_600_000, 60_000, 0);
        Assert.Equal(60_000, ms);
        Assert.Equal("Fallback", source);
    }

    [Fact]
    public void ComputeVideoDurationMs_NegativeRaw_FallsBackToWall()
    {
        var (ms, source) = TsPtsProbe.ComputeVideoDurationMs(1_000_000, 500_000, 10_000, 2_000);
        Assert.Equal(8_000, ms);
        Assert.Equal("Fallback", source);
    }

    [Fact]
    public void ComputeVideoDurationMs_MissingPts_FallsBackToWall()
    {
        var (ms, source) = TsPtsProbe.ComputeVideoDurationMs(null, null, 12_000, 2_000);
        Assert.Equal(10_000, ms);
        Assert.Equal("Fallback", source);
    }
}
