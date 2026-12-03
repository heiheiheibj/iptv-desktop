using System.Text.Json;
using IptvDesktop.Services;

namespace IptvDesktop.Tests;

public class HistoryStoreTests : IDisposable
{
    private readonly string _fileName;

    public HistoryStoreTests()
    {
        _fileName = $"test-recent-{Guid.NewGuid():N}.json";
    }

    public void Dispose()
    {
        var path = CacheStore.PathFor(_fileName);
        if (File.Exists(path))
            File.Delete(path);
    }

    [Fact]
    public void Add_MovesKeyToFrontAndDedups()
    {
        var store = new HistoryStore(_fileName);
        store.Add("a");
        store.Add("b");
        store.Add("a");

        Assert.Equal(new[] { "a", "b" }, store.Keys);
    }

    [Fact]
    public void Add_IgnoresNullOrWhitespace()
    {
        var store = new HistoryStore(_fileName);
        store.Add(null);
        store.Add("");
        store.Add("  ");

        Assert.Empty(store.Keys);
    }

    [Fact]
    public void Add_CapsAtMaxEntries()
    {
        var store = new HistoryStore(_fileName);
        for (var i = 0; i < 60; i++)
            store.Add($"ch{i:00}");

        Assert.Equal(50, store.Keys.Count);
        Assert.Equal("ch59", store.Keys[0]);
    }

    [Fact]
    public async Task Add_DebouncedSave_PersistsItemsWithTimestamp()
    {
        var store = new HistoryStore(_fileName);
        store.Add("channel-1", "央视一套");
        store.Add("channel-2", "凤凰中文"); // 第二次 Add 重置防抖计时

        // 防抖 2 秒：写盘前不应存在文件。
        var path = CacheStore.PathFor(_fileName);
        Assert.False(File.Exists(path));

        await Task.Delay(2600);

        Assert.True(File.Exists(path));
        var json = File.ReadAllText(path);
        using var doc = JsonDocument.Parse(json);
        var items = doc.RootElement.GetProperty("Items");
        Assert.Equal(2, items.GetArrayLength());
        Assert.Equal("channel-2", items[0].GetProperty("Key").GetString());
        Assert.Equal("凤凰中文", items[0].GetProperty("Title").GetString());
        Assert.True(items[0].GetProperty("WatchedAtUtc").GetDateTimeOffset() > DateTimeOffset.UtcNow.AddMinutes(-1));
    }

    [Fact]
    public void Constructor_ReadsLegacyKeysOnlyFormat()
    {
        var path = CacheStore.PathFor(_fileName);
        CacheStore.WriteText(_fileName, "{\"Keys\":[\"legacy-a\",\"legacy-b\"]}");

        var store = new HistoryStore(_fileName);

        Assert.Equal(new[] { "legacy-a", "legacy-b" }, store.Keys);
        var items = store.Items;
        Assert.All(items, i => Assert.Equal(DateTime.MinValue, i.WatchedAtUtc));
    }

    [Fact]
    public void Constructor_MissingFile_StartsEmpty()
    {
        var store = new HistoryStore($"test-recent-missing-{Guid.NewGuid():N}.json");
        Assert.Empty(store.Keys);
    }
}
