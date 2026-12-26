using IptvDesktop.Services;

namespace IptvDesktop.Tests;

public class CacheWriteTests
{
    [Fact]
    public void TextAndLogo_ConcurrentWritesLeaveOneCompleteFileAndIgnoreOldTemp()
    {
        var url = $"https://example.test/{Guid.NewGuid():N}.png";
        var logo = LogoStore.PathFor(url);
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.txt");
        using var image = new System.Drawing.Bitmap(128, 80);
        using var output = new MemoryStream();
        image.Save(output, System.Drawing.Imaging.ImageFormat.Png);
        var bytes = output.ToArray();
        var variants = Enumerable.Range(0, 8).Select(i => new string((char)('A' + i), 20000)).ToArray();
        try
        {
            File.WriteAllText(path + ".tmp", "old");
            File.WriteAllText(logo + ".tmp", "old");
            Parallel.ForEach(variants, value =>
            {
                CacheStore.WriteText(path, value);
                LogoStore.Save(url, bytes);
            });
            Assert.Contains(File.ReadAllText(path), variants);
            Assert.Equal("old", File.ReadAllText(path + ".tmp"));
            Assert.Equal("old", File.ReadAllText(logo + ".tmp"));
            using var saved = System.Drawing.Image.FromFile(logo);
            Assert.Equal(64, saved.Width);
            Assert.Equal(40, saved.Height);
        }
        finally
        {
            foreach (var file in new[] { path, logo, path + ".tmp", logo + ".tmp" })
                File.Delete(file);
        }
    }

    [Fact]
    public void FailedWrite_LeavesOriginalAndRemovesOwnedTemp()
    {
        var file = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.txt");
        try
        {
            CacheStore.WriteText(file, "good");
            Assert.False(CacheStore.TryWriteAtomic(file, stream => stream.WriteByte(0), overwrite: false));
            Assert.False(CacheStore.TryWriteAtomic(file, stream =>
            {
                stream.WriteByte(1);
                throw new IOException("模拟写入中断");
            }));
            using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                CacheStore.WriteText(file, "cannot replace");
            Assert.Equal("good", File.ReadAllText(file));
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(file)!, Path.GetFileName(file) + ".*.tmp"));
        }
        finally { File.Delete(file); }
    }
}
