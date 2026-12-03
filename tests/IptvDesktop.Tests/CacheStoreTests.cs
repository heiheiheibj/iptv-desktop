using System.Text.Json;
using IptvDesktop.Services;

namespace IptvDesktop.Tests;

public class CacheStoreTests : IDisposable
{
    private readonly string _fileName;

    public CacheStoreTests()
    {
        _fileName = $"test-cache-{Guid.NewGuid():N}.json";
    }

    public void Dispose()
    {
        var path = CacheStore.PathFor(_fileName);
        if (File.Exists(path))
            File.Delete(path);
    }

    private sealed class Sample
    {
        public string Name { get; set; } = string.Empty;
        public int Count { get; set; }
        public IptvDesktop.Models.CheckStatus Status { get; set; }
    }

    [Fact]
    public void WriteJson_Then_ReadJson_RoundTrips()
    {
        var value = new Sample { Name = "频道", Count = 3, Status = IptvDesktop.Models.CheckStatus.Online };
        CacheStore.WriteJson(_fileName, value);

        var read = CacheStore.ReadJson<Sample>(_fileName);
        Assert.NotNull(read);
        Assert.Equal("频道", read!.Name);
        Assert.Equal(3, read.Count);
        Assert.Equal(IptvDesktop.Models.CheckStatus.Online, read.Status);
    }

    [Fact]
    public void ReadJson_MissingFile_ReturnsNull()
    {
        Assert.Null(CacheStore.ReadJson<Sample>($"test-cache-missing-{Guid.NewGuid():N}.json"));
    }

    [Fact]
    public void ReadJson_CorruptFile_ReturnsNull()
    {
        CacheStore.WriteText(_fileName, "{{{not json");
        Assert.Null(CacheStore.ReadJson<Sample>(_fileName));
    }

    [Fact]
    public void WriteJson_IsAtomic_NoTmpLeftBehind()
    {
        CacheStore.WriteJson(_fileName, new Sample { Name = "x" });
        var dir = Path.GetDirectoryName(CacheStore.PathFor(_fileName))!;
        var leftovers = Directory.GetFiles(dir, Path.GetFileName(CacheStore.PathFor(_fileName)) + "*.tmp");
        Assert.Empty(leftovers);
    }

    [Fact]
    public async Task WriteJson_ConcurrentWrites_ProduceValidFile()
    {
        const int writers = 16;
        const int iterations = 20;

        var tasks = Enumerable.Range(0, writers).Select(_ => Task.Run(async () =>
        {
            for (var i = 0; i < iterations; i++)
                CacheStore.WriteJson(_fileName, new Sample { Name = "w", Count = i });
            await Task.CompletedTask;
        })).ToArray();

        await Task.WhenAll(tasks);

        // 并发写结束后文件内容必须是完整的合法 JSON（原子替换保证不会读到半个文件）。
        var json = File.ReadAllText(CacheStore.PathFor(_fileName));
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("w", doc.RootElement.GetProperty("Name").GetString());
    }

    [Fact]
    public void ReadText_WriteText_RoundTrips()
    {
        var text = "中文内容\nline2";
        CacheStore.WriteText(_fileName, text);
        Assert.Equal(text, CacheStore.ReadText(_fileName));
    }

    [Fact]
    public void ReadText_MissingFile_ReturnsNull()
    {
        Assert.Null(CacheStore.ReadText($"test-cache-missing-{Guid.NewGuid():N}.json"));
    }
}
