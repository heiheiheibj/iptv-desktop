using IptvDesktop.Services;

namespace IptvDesktop.Tests;

public class FavoriteStoreTests : IDisposable
{
    private readonly string _fileName;

    public FavoriteStoreTests()
    {
        _fileName = $"test-favorites-{Guid.NewGuid():N}.json";
    }

    public void Dispose()
    {
        var path = CacheStore.PathFor(_fileName);
        if (File.Exists(path))
            File.Delete(path);
    }

    [Fact]
    public void Toggle_AddsAndRemoves()
    {
        var store = new FavoriteStore(_fileName);

        Assert.True(store.Toggle("ch1"));
        Assert.True(store.Contains("ch1"));

        Assert.False(store.Toggle("ch1"));
        Assert.False(store.Contains("ch1"));
    }

    [Fact]
    public void Toggle_InvalidId_ReturnsFalse()
    {
        var store = new FavoriteStore(_fileName);
        Assert.False(store.Toggle(null));
        Assert.False(store.Toggle(""));
    }

    [Fact]
    public void Contains_IsCaseInsensitive()
    {
        var store = new FavoriteStore(_fileName);
        store.Toggle("MyChannel");
        Assert.True(store.Contains("mychannel"));
    }

    [Fact]
    public void Save_PersistsToDisk()
    {
        var store1 = new FavoriteStore(_fileName);
        store1.Toggle("ch1");
        store1.Toggle("ch2");

        var store2 = new FavoriteStore(_fileName);
        Assert.True(store2.Contains("ch1"));
        Assert.True(store2.Contains("ch2"));
    }

    [Fact]
    public void Import_MergesAndReturnsAddedCount()
    {
        var store = new FavoriteStore(_fileName);
        store.Toggle("existing");

        var added = store.Import("existing\r\nnew-1\n\n  new-2  \r\n");

        Assert.Equal(2, added);
        Assert.True(store.Contains("new-1"));
        Assert.True(store.Contains("new-2"));
    }

    [Fact]
    public void Export_ListsKeysSortedOnePerLine()
    {
        var store = new FavoriteStore(_fileName);
        store.Toggle("b");
        store.Toggle("a");

        var text = store.Export();
        var lines = text.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(new[] { "a", "b" }, lines);
    }
}
