using IptvDesktop.Services;

namespace IptvDesktop.Tests.Recording;

public class TsSegmentMergerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "iptv-merge-test-" + Guid.NewGuid().ToString("N"));

    public TsSegmentMergerTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); } catch { }
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(187, 0)]
    [InlineData(188, 188)]
    [InlineData(189, 188)]
    [InlineData(376, 376)]
    [InlineData(377, 376)]
    public void TruncateToPacketBoundary_RoundsDown(long input, long expected)
        => Assert.Equal(expected, TsSegmentMerger.TruncateToPacketBoundary(input));

    [Fact]
    public void TruncatePhysical_CutsToPacketBoundary()
    {
        var path = Path.Combine(_dir, "seg.ts");
        File.WriteAllBytes(path, new byte[377]);
        var valid = TsSegmentMerger.TruncatePhysical(path);
        Assert.Equal(376, valid);
        Assert.Equal(376, new FileInfo(path).Length);
    }

    [Fact]
    public void TruncatePhysical_IgnoresStaleLedgerBytes_KeepsAllFlushedData()
    {
        // 修复 P0-1：账本字节数是 5 秒心跳旧快照，不能据此砍掉已落盘的最后几秒
        var path = Path.Combine(_dir, "seg.ts");
        File.WriteAllBytes(path, new byte[1000]);
        var valid = TsSegmentMerger.TruncatePhysical(path, ledgerBytes: 190);
        Assert.Equal(940, valid); // 1000 按 188 对齐 = 940（188×5），不用旧值 190
        Assert.Equal(940, new FileInfo(path).Length);
    }

    [Fact]
    public void MergeSegments_ConcatenatesInOrder_AndTruncatesTails()
    {
        var a = Path.Combine(_dir, "seg-001.ts");
        var b = Path.Combine(_dir, "seg-002.ts");
        var target = Path.Combine(_dir, "joined.ts");
        var pa = new byte[188];
        Array.Fill(pa, (byte)0x47);
        pa[1] = 1;
        var pb = new byte[188];
        Array.Fill(pb, (byte)0x47);
        pb[1] = 2;
        File.WriteAllBytes(a, pa.Concat(new byte[5]).ToArray());
        File.WriteAllBytes(b, pb);

        var written = TsSegmentMerger.MergeSegments(new[] { a, b }, target);

        Assert.Equal(376, written);
        var bytes = File.ReadAllBytes(target);
        Assert.Equal(376, bytes.Length);
        Assert.Equal(1, bytes[1]);
        Assert.Equal(2, bytes[189]);
        Assert.False(File.Exists(target + ".merging.tmp"));
    }

    [Fact]
    public void MergeSegments_MissingSegment_Throws()
    {
        var target = Path.Combine(_dir, "joined.ts");
        Assert.Throws<FileNotFoundException>(() =>
            TsSegmentMerger.MergeSegments(new[] { Path.Combine(_dir, "missing.ts") }, target));
        Assert.False(File.Exists(target));
    }
}
