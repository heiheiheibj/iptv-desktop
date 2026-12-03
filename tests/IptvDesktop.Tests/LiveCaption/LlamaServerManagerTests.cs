using IptvDesktop.LiveCaption.Translation;
using Xunit;

namespace IptvDesktop.Tests.LiveCaption;

public class LlamaServerManagerTests
{
    private const string Model = "fake.gguf";

    [Fact]
    public void ShouldUseGpu_WhenCudaAvailableAndPreferred()
    {
        string cuda = TestExecutable.Create();
        try
        {
            using var manager = new LlamaServerManager(
                "cpu.exe", cuda, Model, cudaDetector: () => true);
            Assert.True(manager.ShouldUseGpu());
        }
        finally { TestExecutable.Delete(cuda); }
    }

    [Fact]
    public void ShouldUseGpu_WhenCudaUnavailable_ReturnsFalse()
    {
        string cuda = TestExecutable.Create();
        try
        {
            using var manager = new LlamaServerManager(
                "cpu.exe", cuda, Model, cudaDetector: () => false);
            Assert.False(manager.ShouldUseGpu());
        }
        finally { TestExecutable.Delete(cuda); }
    }

    [Fact]
    public void ShouldUseGpu_WhenGpuNotPreferred_DoesNotDetect()
    {
        string cuda = TestExecutable.Create();
        try
        {
            bool detected = false;
            using var manager = new LlamaServerManager(
                "cpu.exe", cuda, Model, preferGpu: false,
                cudaDetector: () => { detected = true; return true; });
            Assert.False(manager.ShouldUseGpu());
            Assert.False(detected);
        }
        finally { TestExecutable.Delete(cuda); }
    }

    [Fact]
    public void ShouldUseGpu_WhenCudaExecutableMissing_ReturnsFalse()
    {
        using var manager = new LlamaServerManager(
            "cpu.exe", "does-not-exist.exe", Model, cudaDetector: () => true);
        Assert.False(manager.ShouldUseGpu());
    }

    private static class TestExecutable
    {
        public static string Create()
        {
            string path = Path.Combine(Path.GetTempPath(), $"iptv-cuda-{Guid.NewGuid():N}.exe");
            File.WriteAllText(path, "");
            return path;
        }

        public static void Delete(string path)
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }
}
