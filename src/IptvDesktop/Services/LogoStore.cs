using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using IptvDesktop.Models;

namespace IptvDesktop.Services;

public static class LogoStore
{
    private const string FailedFile = "logos-failed.json";
    private const int MaxLogoBytes = 2 * 1024 * 1024;
    private static readonly TimeSpan FailedRetryTtl = TimeSpan.FromDays(7);
    private static readonly string DirectoryPath = Path.Combine(CacheStore.CacheDirectory, "logos");
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(5),
        MaxConnectionsPerServer = 16,
        AutomaticDecompression = DecompressionMethods.All
    })
    { Timeout = TimeSpan.FromSeconds(5) };

    static LogoStore() => Directory.CreateDirectory(DirectoryPath);

    internal sealed class FailedLogoCache
    {
        public Dictionary<string, string> FailedAtUtc { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public static string PathFor(string url)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(url));
        return Path.Combine(DirectoryPath, Convert.ToHexString(hash)[..24] + ".img");
    }

    /// <summary>仅判断台标文件是否已缓存（不做图片解码，可在 UI 线程安全调用）。</summary>
    public static bool Exists(string url) => File.Exists(PathFor(url));

    public static Image? Load(string url)
    {
        var path = PathFor(url);
        if (!File.Exists(path))
            return null;
        try
        {
            var bytes = File.ReadAllBytes(path);
            if (!IsSupportedRasterHeader(bytes))
            {
                TryDelete(path);
                return null;
            }
            using var stream = new MemoryStream(bytes);
            using var image = Image.FromStream(stream);
            return new Bitmap(image);
        }
        catch
        {
            TryDelete(path);
            return null;
        }
    }

    /// <summary>加载并缩放为轻量缩略图，大幅降低网格内存占用与 GDI 绘制开销。</summary>
    public static Image? LoadThumbnail(string url, int maxSize = 64)
    {
        using var full = Load(url);
        if (full is null)
            return null;
        return ResizeToThumbnail(full, maxSize);
    }

    public static void Save(string url, byte[] bytes)
    {
        if (!IsSupportedRasterHeader(bytes))
            return;
        try
        {
            var path = PathFor(url);
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            // 缓存写入失败不影响播放与浏览。
        }
    }

    public static async Task<Image?> DownloadAsync(string url, CancellationToken cancellationToken = default)
    {
        return await DownloadThumbnailAsync(url, 0, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<Image?> DownloadThumbnailAsync(string url, int maxSize = 64, CancellationToken cancellationToken = default)
    {
        try
        {
            var bytes = await DownloadBytesLimitedAsync(url, cancellationToken).ConfigureAwait(false);
            if (bytes is null || !IsSupportedRasterHeader(bytes))
                return null;
            Save(url, bytes);
            using var stream = new MemoryStream(bytes);
            using var image = Image.FromStream(stream);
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
                    try
                    {
                        var bytes = await DownloadBytesLimitedAsync(url, ct).ConfigureAwait(false);
                        if (bytes is not null && IsSupportedRasterHeader(bytes))
                        {
                            Save(url, bytes);
                            Interlocked.Increment(ref saved);
                        }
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
            await Task.Run(() =>
            {
                foreach (var url in urls)
                {
                    if (Exists(url))
                        failed.Remove(url);
                    else
                        failed[url] = DateTimeOffset.UtcNow.ToString("O");
                }
                CacheStore.WriteJson(FailedFile, new FailedLogoCache { FailedAtUtc = failed });
            }).ConfigureAwait(false);
        }

        return saved;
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
