namespace IptvDesktop.Services;

/// <summary>TS 分段对齐、物理截断与顺序合并。纯文件逻辑，不依赖 VLC。</summary>
public static class TsSegmentMerger
{
    public const int TsPacketSize = 188;

    public static long TruncateToPacketBoundary(long length)
        => length <= 0 ? 0 : length - (length % TsPacketSize);

    /// <summary>
    /// 把文件物理截断到 188 整数倍。只按磁盘当前实际长度对齐——
    /// 账本里的字节数是 5 秒心跳快照，拿它截短会砍掉最后几秒已落盘的有效数据。
    /// </summary>
    public static long TruncatePhysical(string path, long? ledgerBytes = null)
    {
        if (!File.Exists(path))
            return 0;
        var actual = new FileInfo(path).Length;
        var valid = TruncateToPacketBoundary(actual);
        if (valid == actual)
            return valid;

        using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 65536);
        fs.SetLength(valid);
        fs.Flush(true);
        AppLog.Warn($"[Record] 段尾 {actual - valid} 字节不足一个 TS 包，已物理截断：{Path.GetFileName(path)}");
        return valid;
    }

    /// <summary>按 188 字节包顺序拼接。返回写入字节总数。</summary>
    public static long MergeSegments(IReadOnlyList<string> segmentPaths, string targetPath, IProgress<long>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(segmentPaths);
        var tempPath = targetPath + ".merging.tmp";
        try
        {
            long written = 0;
            using (var output = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
            {
                foreach (var segment in segmentPaths)
                {
                    if (!File.Exists(segment))
                        throw new FileNotFoundException("录像分段缺失", segment);

                    var valid = TruncateToPacketBoundary(new FileInfo(segment).Length);
                    using var input = new FileStream(segment, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
                    var packet = new byte[TsPacketSize];
                    long offset = 0;
                    int badPackets = 0;
                    while (offset + TsPacketSize <= valid)
                    {
                        var read = ReadExact(input, packet, TsPacketSize);
                        if (read != TsPacketSize)
                            break;
                        if (packet[0] != 0x47)
                            badPackets++;
                        output.Write(packet, 0, TsPacketSize);
                        offset += TsPacketSize;
                        written += TsPacketSize;
                    }
                    if (badPackets > 0)
                        AppLog.Warn($"[Record] 段 {Path.GetFileName(segment)} 有 {badPackets} 个包同步字节异常：{badPackets}");
                    progress?.Report(written);
                }
                output.Flush(true);
            }
            File.Move(tempPath, targetPath, overwrite: false);
            return written;
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }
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
