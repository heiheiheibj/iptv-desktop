using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using IptvDesktop.Models;

namespace IptvDesktop.Services;

public static class LogoStore
{
    private const string FailedFile = "logos-failed.json";
    private const int MaxLogoBytes = 2 * 1024 * 1024;
    private const int MaxLogoDimension = 2048;
    /// <summary>磁盘缓存统一归一化的边长：界面只需 48px 缩略图，64px 留 HiDPI 余量。</summary>
    private const int CacheThumbnailSize = 64;
    private const string NormalizedMarkerFile = "logos-normalized-v2.marker";
    private static readonly TimeSpan FailedRetryTtl = TimeSpan.FromDays(7);
    private static readonly string DirectoryPath = ResolveDirectory();
    /// <summary>发布包内置的台标种子目录与压缩包（命中则不再下载）。</summary>
    private static readonly string SeedDirectory = Path.Combine(AppContext.BaseDirectory, "logos-seed");
    private static readonly string SeedZipPath = Path.Combine(AppContext.BaseDirectory, "logos-seed.zip");
    private static readonly object _seedZipLock = new();
    private static ZipArchive? _seedZip;
    /// <summary>种子目录下的文件名集合：Exists 每次扫描上万 URL，改为内存查询避免重复文件 stat。</summary>
    private static HashSet<string> _seedNames = LoadSeedNames();
    /// <summary>进程内下载去重：界面按需加载与后台批量缓存同时命中同一 URL 时只发一次请求。</summary>
    private static readonly ConcurrentDictionary<string, Lazy<Task<byte[]?>>> InFlightDownloads = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(5),
        MaxConnectionsPerServer = 16,
        AutomaticDecompression = DecompressionMethods.All
    })
    { Timeout = TimeSpan.FromSeconds(5) };

    private static string ResolveDirectory()
    {
        var primary = Path.Combine(CacheStore.CacheDirectory, "logos");
        if (TryPrepare(primary))
            return primary;

        var fallback = Path.Combine(Path.GetTempPath(), "IptvDesktop", "v1", "logos");
        if (TryPrepare(fallback))
            return fallback;

        return primary;
    }

    private static bool TryPrepare(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            var probe = Path.Combine(path, ".write-test");
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal sealed class FailedLogoCache
    {
        public Dictionary<string, string> FailedAtUtc { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static string HashName(string url)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(url));
        return Convert.ToHexString(hash)[..24] + ".img";
    }

    public static string PathFor(string url) => Path.Combine(DirectoryPath, HashName(url));

    /// <summary>重新扫描种子目录索引（发布包升级或目录中新增文件时调用）。</summary>
    public static void RefreshSeedNames() => Volatile.Write(ref _seedNames, LoadSeedNames());

    /// <summary>用户缓存目录的文件名索引：Exists 每次扫描上万 URL，逐个 File.Exists stat 太重，改为内存查询。</summary>
    private static readonly object _cacheNamesLock = new();
    private static HashSet<string> _cacheNames = LoadCacheNames();

    private static HashSet<string> LoadCacheNames()
    {
        try
        {
            return Directory.Exists(DirectoryPath)
                ? Directory.GetFiles(DirectoryPath, "*.img")
                    .Select(p => Path.GetFileName(p)!)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>本进程成功落盘一个台标文件后登记索引（台标文件不会被删除，索引无需失效逻辑）。</summary>
    private static void RememberCachedFile(string path)
    {
        var name = Path.GetFileName(path);
        lock (_cacheNamesLock)
            _cacheNames.Add(name);
    }

    /// <summary>仅判断台标是否已可用（用户缓存或发布包种子，均不做解码），可在 UI 线程安全调用。</summary>
    public static bool Exists(string url)
    {
        var name = HashName(url);
        lock (_cacheNamesLock)
        {
            if (_cacheNames.Contains(name))
                return true;
        }
        return Volatile.Read(ref _seedNames).Contains(name);
    }

    private static HashSet<string> LoadSeedNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (Directory.Exists(SeedDirectory))
            {
                foreach (var p in Directory.GetFiles(SeedDirectory, "*.img"))
                    names.Add(Path.GetFileName(p)!);
            }
        }
        catch
        {
        }

        try
        {
            lock (_seedZipLock)
            {
                var archive = GetOrOpenSeedZipLocked();
                if (archive is not null)
                {
                    foreach (var entry in archive.Entries)
                    {
                        if (entry.Name.EndsWith(".img", StringComparison.OrdinalIgnoreCase))
                            names.Add(entry.Name);
                    }
                }
            }
        }
        catch
        {
        }

        return names;
    }

    private static ZipArchive? GetOrOpenSeedZipLocked()
    {
        if (_seedZip is not null)
            return _seedZip;
        if (!File.Exists(SeedZipPath))
            return null;
        _seedZip = ZipFile.OpenRead(SeedZipPath);
        return _seedZip;
    }

    private static byte[]? TryReadSeedBytes(string fileName)
    {
        var rawPath = Path.Combine(SeedDirectory, fileName);
        var fromDir = TryReadCached(rawPath);
        if (fromDir is not null)
            return fromDir;

        try
        {
            lock (_seedZipLock)
            {
                var entry = GetOrOpenSeedZipLocked()?.GetEntry(fileName);
                if (entry is null)
                    return null;
                using var stream = entry.Open();
                using var ms = new MemoryStream((int)Math.Min(entry.Length, MaxLogoBytes));
                stream.CopyTo(ms);
                return ms.ToArray();
            }
        }
        catch
        {
            return null;
        }
    }

    private static void TryWriteSeedBytesToCache(byte[] bytes, string cachePath)
    {
        try
        {
            if (!File.Exists(cachePath))
            {
                File.WriteAllBytes(cachePath, bytes);
                RememberCachedFile(cachePath);
            }
        }
        catch
        {
        }
    }

    public static Image? Load(string url) => LoadCore(url, thumbnailMaxSize: null);

    /// <summary>加载并缩放为轻量缩略图，仅解码与缩放一次以降低内存分配与 GC 压力。</summary>
    public static Image? LoadThumbnail(string url, int maxSize = 64) => LoadCore(url, thumbnailMaxSize: maxSize);

    private static Image? LoadCore(string url, int? thumbnailMaxSize)
    {
        var path = PathFor(url);
        var bytes = TryReadCached(path);
        if (bytes is null)
        {
            // 用户缓存未命中时回退到发布包种子目录或压缩包，命中后写回用户缓存，后续走正常路径。
            bytes = TryReadSeedBytes(HashName(url));
            if (bytes is null)
                return null;
            TryWriteSeedBytesToCache(bytes, path);
        }

        try
        {
            if (!IsSupportedRasterHeader(bytes))
            {
                TryDelete(path);
                return null;
            }
            using var stream = new MemoryStream(bytes);
            using var image = Image.FromStream(stream);
            if (image.Width > MaxLogoDimension || image.Height > MaxLogoDimension)
            {
                // 超大图对网格绘制没有收益，反而拖慢解码/缩放，直接清除。
                TryDelete(path);
                return null;
            }
            if (image.Width > CacheThumbnailSize || image.Height > CacheThumbnailSize)
            {
                // 旧版残留的大图懒清理：顺手重写成归一化小图。
                RewriteShrunk(path, image);
            }
            return thumbnailMaxSize is { } maxSize
                ? ResizeToThumbnail(image, maxSize)
                : new Bitmap(image);
        }
        catch
        {
            TryDelete(path);
            return null;
        }
    }

    private static byte[]? TryReadCached(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllBytes(path) : null;
        }
        catch
        {
            return null;
        }
    }

    public static void Save(string url, byte[] bytes)
    {
        try
        {
            // 落盘前解码验证并归一化：损坏图拒收，大图缩到 CacheThumbnailSize 的 PNG，
            // 缓存里永远只存界面够用的小图（原图尺寸对缩略图绘制没有收益）。
            var normalized = NormalizeForCache(bytes);
            if (normalized is null)
                return;

            var path = PathFor(url);
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, normalized);
            File.Move(tmp, path, overwrite: true);
            RememberCachedFile(path);
        }
        catch
        {
            // 缓存写入失败不影响播放与浏览。
        }
    }

    /// <summary>解码验证 + 归一化：返回应写入缓存的字节；无法解码返回 null。</summary>
    private static byte[]? NormalizeForCache(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes);
            using var image = Image.FromStream(stream);
            if (image.Width > CacheThumbnailSize || image.Height > CacheThumbnailSize)
            {
                using var shrunk = ResizeToThumbnail(image, CacheThumbnailSize);
                using var outStream = new MemoryStream();
                shrunk.Save(outStream, ImageFormat.Png);
                return outStream.ToArray();
            }
            // 已经足够小，原样保存（保留透明度与原格式）。
            return bytes;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>由已解码的原图直接编码归一化小图落盘（PNG 无损，≤64px 时为原尺寸副本）。</summary>
    private static void WriteNormalized(string url, Image image)
    {
        try
        {
            using var thumb = ResizeToThumbnail(image, CacheThumbnailSize);
            using var outStream = new MemoryStream();
            thumb.Save(outStream, ImageFormat.Png);
            var path = PathFor(url);
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, outStream.ToArray());
            File.Move(tmp, path, overwrite: true);
            RememberCachedFile(path);
        }
        catch
        {
            // 缓存写入失败不影响播放与浏览。
        }
    }

    /// <summary>
    /// 存量缓存一次性迁移：把旧版本落盘的原图洗成归一化小图（后台调用）。
    /// 用标记文件保证整个生命周期只跑一次；超过小文件阈值的才解码缩放。
    /// </summary>
    public static void NormalizeExistingCache()
    {
        try
        {
            var marker = CacheStore.PathFor(NormalizedMarkerFile);
            if (File.Exists(marker))
                return;
            if (!Directory.Exists(DirectoryPath))
            {
                TryWriteMarker(marker);
                return;
            }

            var files = Directory.GetFiles(DirectoryPath, "*.img");
            Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = 4 }, path =>
            {
                try
                {
                    var bytes = File.ReadAllBytes(path);
                    if (!IsSupportedRasterHeader(bytes))
                    {
                        TryDelete(path);
                        return;
                    }
                    using var stream = new MemoryStream(bytes);
                    using var image = Image.FromStream(stream);
                    if (image.Width <= CacheThumbnailSize && image.Height <= CacheThumbnailSize)
                        return;
                    using var shrunk = ResizeToThumbnail(image, CacheThumbnailSize);
                    using var outStream = new MemoryStream();
                    shrunk.Save(outStream, ImageFormat.Png);
                    var tmp = path + ".tmp";
                    File.WriteAllBytes(tmp, outStream.ToArray());
                    File.Move(tmp, path, overwrite: true);
                }
                catch
                {
                    // 单个文件失败跳过，不阻塞整体迁移。
                }
            });

            TryWriteMarker(marker);
        }
        catch
        {
            // 迁移失败不影响功能，下次启动重试。
        }
    }

    private static void TryWriteMarker(string path)
    {
        try { File.WriteAllText(path, DateTimeOffset.UtcNow.ToString("O")); } catch { }
    }

    /// <summary>把缓存文件重写为归一化小图（旧大图的懒清理）。</summary>
    private static void RewriteShrunk(string path, Image image)
    {
        try
        {
            using var shrunk = ResizeToThumbnail(image, CacheThumbnailSize);
            using var outStream = new MemoryStream();
            shrunk.Save(outStream, ImageFormat.Png);
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, outStream.ToArray());
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            // 重写失败不影响本次使用。
        }
    }

    public static async Task<Image?> DownloadAsync(string url, CancellationToken cancellationToken = default)
    {
        return await DownloadThumbnailAsync(url, 0, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<Image?> DownloadThumbnailAsync(string url, int maxSize = 64, CancellationToken cancellationToken = default)
    {
        if (!NetworkStatus.IsOnline)
            return null;

        try
        {
            var bytes = await FetchOnceAsync(url, cancellationToken).ConfigureAwait(false);
            if (bytes is null || !IsSupportedRasterHeader(bytes))
                return null;

            // 只解码一次原图：小图编码落盘 + 返回界面所需缩略图，均从这份解码结果派生。
            using var stream = new MemoryStream(bytes);
            using var image = Image.FromStream(stream);
            if (image.Width > MaxLogoDimension || image.Height > MaxLogoDimension)
                return null;

            WriteNormalized(url, image);
            return maxSize > 0 ? ResizeToThumbnail(image, maxSize) : new Bitmap(image);
        }
        catch
        {
            return null;
        }
    }

    public static async Task<int> CacheAllAsync(
        IEnumerable<Channel> channels,
        int concurrency,
        IProgress<(int Done, int Total)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!NetworkStatus.IsOnline)
            return 0;

        var failed = await Task.Run(
            () => CacheStore.ReadJson<FailedLogoCache>(FailedFile)?.FailedAtUtc
                ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            cancellationToken).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;

        var urls = await Task.Run(() => channels
            .Where(c => !string.IsNullOrWhiteSpace(c.Logo))
            .Select(c => c.Logo!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(url => !Exists(url))
            .Where(url => !failed.TryGetValue(url, out var ts)
                || !DateTimeOffset.TryParse(ts, out var t)
                || now - t >= FailedRetryTtl)
            .ToArray(), cancellationToken).ConfigureAwait(false);

        if (urls.Length == 0)
            return 0;

        var done = 0;
        var saved = 0;
        var attempted = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        progress?.Report((0, urls.Length));

        var reportClock = Stopwatch.StartNew();
        long lastReportMs = -100;

        try
        {
            await Parallel.ForEachAsync(urls,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Clamp(concurrency, 1, 16),
                    CancellationToken = cancellationToken
                },
                async (url, ct) =>
                {
                    attempted[url] = 0;
                    try
                    {
                        ct.ThrowIfCancellationRequested();
                        var bytes = await FetchOnceAsync(url, ct).ConfigureAwait(false);
                        if (bytes is not null && IsSupportedRasterHeader(bytes))
                        {
                            using var stream = new MemoryStream(bytes);
                            using var image = Image.FromStream(stream);
                            if (image.Width <= MaxLogoDimension && image.Height <= MaxLogoDimension)
                            {
                                WriteNormalized(url, image);
                                Interlocked.Increment(ref saved);
                                attempted[url] = 1;
                            }
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                        // 失效台标跳过。
                    }
                    finally
                    {
                        var completed = Interlocked.Increment(ref done);
                        var elapsed = reportClock.ElapsedMilliseconds;
                        var prev = Interlocked.Read(ref lastReportMs);
                        if (completed >= urls.Length || (elapsed - prev >= 100 &&
                            Interlocked.CompareExchange(ref lastReportMs, elapsed, prev) == prev))
                        {
                            progress?.Report((completed, urls.Length));
                        }
                    }
                }).ConfigureAwait(false);
        }
        finally
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                await Task.Run(() =>
                {
                    var stamp = DateTimeOffset.UtcNow.ToString("O");
                    foreach (var url in urls)
                    {
                        if (Exists(url))
                            failed.Remove(url);
                        else if (attempted.TryGetValue(url, out var ok) && ok == 0)
                            failed[url] = stamp;
                    }
                    CacheStore.WriteJson(FailedFile, new FailedLogoCache { FailedAtUtc = failed });
                }).ConfigureAwait(false);
            }
        }

        return saved;
    }

    /// <summary>
    /// 进程内 single-flight：同一 URL 的并发下载共享同一请求。
    /// 取消只结束本调用者的等待，不影响底层请求；条目在底层真正完成后才移除，避免取消期间重复下载。
    /// </summary>
    private static async Task<byte[]?> FetchOnceAsync(string url, CancellationToken ct)
    {
        var lazy = InFlightDownloads.GetOrAdd(url, key =>
            new Lazy<Task<byte[]?>>(
                () => DownloadBytesLimitedAsync(key, CancellationToken.None),
                LazyThreadSafetyMode.ExecutionAndPublication));
        var task = lazy.Value;
        // 只有任务真正完成才从表中移除；取消等待不会让后续调用者重复发起请求。
        _ = task.ContinueWith(_ => ((System.Collections.Generic.ICollection<KeyValuePair<string, Lazy<Task<byte[]?>>>>)InFlightDownloads)
                .Remove(new KeyValuePair<string, Lazy<Task<byte[]?>>>(url, lazy)),
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        if (ct.CanBeCanceled)
        {
            var completed = await Task.WhenAny(task, Task.Delay(Timeout.Infinite, ct)).ConfigureAwait(false);
            if (completed != task)
                return null;
        }
        return await task.ConfigureAwait(false);
    }

    private static async Task<byte[]?> DownloadBytesLimitedAsync(string url, CancellationToken ct)
    {
        using var response = await Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return null;
        if (response.Content.Headers.ContentLength is > MaxLogoBytes)
            return null;

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            if (ms.Length + read > MaxLogoBytes)
                return null;
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    private static Bitmap ResizeToThumbnail(Image source, int maxSize)
    {
        if (source.Width <= maxSize && source.Height <= maxSize)
            return new Bitmap(source);

        var scale = Math.Min((float)maxSize / source.Width, (float)maxSize / source.Height);
        var w = Math.Max(1, (int)Math.Round(source.Width * scale));
        var h = Math.Max(1, (int)Math.Round(source.Height * scale));
        var dest = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(dest);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.SmoothingMode = SmoothingMode.HighQuality;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.DrawImage(source, 0, 0, w, h);
        return dest;
    }

    /// <summary>识别 PNG / JPEG / GIF / BMP / ICO，过滤 HTML 错误页与 SVG 等 GDI+ 不支持的格式。</summary>
    private static bool IsSupportedRasterHeader(ReadOnlySpan<byte> data)
    {
        if (data.Length < 8)
            return false;
        // PNG: 89 50 4E 47
        if (data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47)
            return true;
        // JPEG: FF D8 FF
        if (data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
            return true;
        // GIF: GIF8
        if (data[0] == (byte)'G' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'8')
            return true;
        // BMP: BM
        if (data[0] == (byte)'B' && data[1] == (byte)'M')
            return true;
        // ICO: 00 00 01 00
        if (data[0] == 0x00 && data[1] == 0x00 && data[2] == 0x01 && data[3] == 0x00)
            return true;
        return false;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { }
    }
}
