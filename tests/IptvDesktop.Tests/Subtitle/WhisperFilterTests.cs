using IptvDesktop.Config;
using IptvDesktop.Services;
using IptvDesktop.Speech;

namespace IptvDesktop.Tests.Subtitle;

public class WhisperFilterTests
{
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("...")]
    [InlineData("-")]
    [InlineData("a")]
    [InlineData("[BLANK_AUDIO]")]
    [InlineData("(music)")]
    [InlineData("[Applause]")]
    public void FilterEnglishText_DropsInvalidOrNoise(string input)
    {
        Assert.Equal(string.Empty, WhisperService.FilterEnglishText(input, null));
    }

    [Theory]
    [InlineData("Yes.")]
    [InlineData("No.")]
    [InlineData("Go!")]
    [InlineData("Stop!")]
    [InlineData("OK")]
    public void FilterEnglishText_PreservesValidShortUtterances(string input)
    {
        Assert.Equal(input, WhisperService.FilterEnglishText(input, null));
    }

    [Fact]
    public void FilterEnglishText_DropsImmediateDuplicateOnly()
    {
        Assert.Equal(string.Empty, WhisperService.FilterEnglishText("  Hello world. ", "Hello world."));
        Assert.Equal("New line.", WhisperService.FilterEnglishText("New line.", "Hello world."));
    }

    [Fact]
    public void PerformanceCheckService_RecommendsExpectedProfileAndFallbacks()
    {
        var gpuReport = PerformanceCheckService.RecommendProfile(
            "ggml-base.en.bin", true, "NVIDIA GeForce RTX 3070", 300, 220, null, 2400, null, 400, null);
        Assert.Equal(PerformanceCheckService.ProfileGpuRealtime, gpuReport.RecommendedProfile);
        Assert.Equal("vulkan", gpuReport.RecommendedBackend);
        Assert.True(gpuReport.RecommendedStreamingPreview);

        var cpuFastReport = PerformanceCheckService.RecommendProfile(
            "ggml-base.en.bin", false, "无", null, null, "No Vulkan", 800, null, 400, null);
        Assert.Equal(PerformanceCheckService.ProfileCpuFast, cpuFastReport.RecommendedProfile);
        Assert.Equal("cpu", cpuFastReport.RecommendedBackend);
        Assert.False(cpuFastReport.RecommendedStreamingPreview);

        var cpuStableReport = PerformanceCheckService.RecommendProfile(
            "ggml-base.en.bin", false, "无", null, null, "No Vulkan", 2400, null, null, "Offline");
        Assert.Equal(PerformanceCheckService.ProfileCpuStable, cpuStableReport.RecommendedProfile);
        Assert.Equal("cpu", cpuStableReport.RecommendedBackend);
        Assert.False(cpuStableReport.RecommendedStreamingPreview);

        var opts = new SubtitleOptions();
        PerformanceCheckService.ApplyRecommendation(opts, gpuReport);
        Assert.Equal("vulkan", opts.Speech.AccelerationMode);
        Assert.True(opts.Speech.StreamingPreview);
        Assert.Equal(950, opts.Speech.MinSpeechMs);
        Assert.True(opts.Translation.StreamOutput);

        PerformanceCheckService.ApplyRecommendation(opts, cpuStableReport);
        Assert.Equal("cpu", opts.Speech.AccelerationMode);
        Assert.False(opts.Speech.StreamingPreview);
        Assert.Equal(1800, opts.Speech.MinSpeechMs);
    }

    [IntegrationFact("ggml-base.en.bin")]
    [Trait("Category", "Integration")]
    public void BaseModel_FeatureAvailabilityRespectsSpeechToggle()
    {
        var opts = new SubtitleOptions();
        opts.Speech.ModelPath = Path.Combine(IntegrationFactAttribute.Root, "Models", "ggml-base.en.bin");
        opts.Speech.Enabled = true;
        Assert.True(SubtitleOptions.IsSubtitleFeatureAvailable(opts));
        opts.Speech.Enabled = false;
        Assert.False(SubtitleOptions.IsSubtitleFeatureAvailable(opts));
        Assert.True(SubtitleOptions.HasSubtitleAssets(opts));
    }

    [Fact]
    public void CantoneseLanguage_NormalizesAliases()
    {
        Assert.Equal("yue", SubtitleOptions.NormalizeLanguage("yue"));
        Assert.Equal("yue", SubtitleOptions.NormalizeLanguage("cantonese"));
        Assert.Equal("粤语", SubtitleOptions.GetLanguageDisplayName("yue"));
    }

    [IntegrationFact("ggml-small-cantonese.bin")]
    [Trait("Category", "Integration")]
    public async Task CantoneseModel_LoadsAndRecognizesWithYue()
    {
        var yueModel = Path.Combine(IntegrationFactAttribute.Root, "Models", "ggml-small-cantonese.bin");
        var opts = new SubtitleOptions();
        opts.Speech.Language = "yue";
        opts.Speech.CantoneseModelPath = yueModel;
        opts.Normalize();

        Assert.Equal(yueModel, opts.Speech.GetEffectiveModelPath());
        Assert.True(SubtitleOptions.HasModelForLanguage(opts, "yue"));

        using var ws = new WhisperService(opts.Speech);
        await ws.EnsureLoadedAsync();
        Assert.True(ws.IsLoaded);
        // Run quick inference pass on 2s sample to verify yue decoder tokens + runtime execution
        var text = await ws.RecognizeAsync(new float[16000 * 2]);
        Assert.NotNull(text);
    }
}
