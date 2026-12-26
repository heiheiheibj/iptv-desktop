using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using IptvDesktop.Config;
using IptvDesktop.Speech;
using IptvDesktop.Translation;
using Whisper.net;
using Whisper.net.Logger;

namespace IptvDesktop.Services;

public sealed record SubtitlePerformanceReport(
    string ModelFileName,
    bool GpuSupported,
    string GpuDeviceName,
    long? GpuWarmupMs,
    long? GpuSteadyMs,
    string? GpuError,
    long? CpuMs,
    string? CpuError,
    long? TranslationMs,
    string? TranslationNote,
    string RecommendedProfile,
    string RecommendedTitle,
    string RecommendedBackend,
    bool RecommendedStreamingPreview,
    string EstimatedLatencyText);

/// <summary>
/// 字幕性能检查与自动降级推荐器：实测本机 GPU (Vulkan) 与 CPU 识别耗时以及翻译响应耗时，
/// 输出可落盘的推荐配置（有独显走 GPU + 方案 2 流式准实时，无独显自动降级为 CPU 方案）。
/// </summary>
public static class PerformanceCheckService
{
    public const string ProfileGpuRealtime = "gpu-realtime";
    public const string ProfileCpuFast = "cpu-fast";
    public const string ProfileCpuStable = "cpu-stable";

    public static async Task<SubtitlePerformanceReport> RunAsync(
        SubtitleOptions options,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Normalize();

        var modelPath = ResolveAnyAvailableModel(options);
        if (string.IsNullOrEmpty(modelPath) || !File.Exists(modelPath))
            throw new FileNotFoundException("未找到可用的 Whisper 语音模型文件，无法运行字幕性能检查。");

        var modelName = Path.GetFileName(modelPath);
        var language = SubtitleOptions.NormalizeLanguage(options.Speech.Language);
        if (modelName.Contains("base.en", StringComparison.OrdinalIgnoreCase))
            language = "en";

        var testAudio = CreateBenchmarkAudio(seconds: 3);
        int threads = options.Speech.WhisperThreads;

        bool gpuSupported = false;
        string gpuDeviceName = "未检测到可用 Vulkan GPU";
        long? gpuWarmupMs = null;
        long? gpuSteadyMs = null;
        string? gpuError = null;

        progress?.Report("正在探测 GPU (Vulkan) 加速能力…");
        string? capturedGpuName = null;
        using var logHook = LogProvider.AddLogger((level, msg) =>
        {
            if (string.IsNullOrWhiteSpace(msg))
                return;
            var match = Regex.Match(msg, @"ggml_vulkan:\s*\d+\s*=\s*([^|\r\n]+)");
            if (match.Success)
                capturedGpuName = match.Groups[1].Value.Trim();
        });

        await Task.Run(async () =>
        {
            bool hasVulkan = WhisperService.ConfigureNativeLibraryPath(preferVulkan: true);
            if (!hasVulkan)
            {
                gpuError = "系统未提供 Vulkan 驱动或缺少 Vulkan 运行库";
                return;
            }

            await WhisperService.GlobalNativeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                try
                {
                    using var gpuFactory = WhisperFactory.FromPath(modelPath, new WhisperFactoryOptions { UseGpu = true });
                    using var gpuProcessor = BuildBenchmarkProcessor(gpuFactory, language, threads);

                    progress?.Report("正在测试 GPU 首次预热与稳态识别耗时…");
                    var sw1 = Stopwatch.StartNew();
                    await DrainAsync(gpuProcessor, testAudio, cancellationToken).ConfigureAwait(false);
                    sw1.Stop();
                    gpuWarmupMs = sw1.ElapsedMilliseconds;

                    var sw2 = Stopwatch.StartNew();
                    await DrainAsync(gpuProcessor, testAudio, cancellationToken).ConfigureAwait(false);
                    sw2.Stop();
                    gpuSteadyMs = sw2.ElapsedMilliseconds;

                    gpuSupported = true;
                    gpuDeviceName = string.IsNullOrWhiteSpace(capturedGpuName) ? "Vulkan GPU" : capturedGpuName;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    gpuError = ex.Message;
                    gpuSupported = false;
                    AppLog.Warn($"[PerfCheck] GPU 基准失败，将评估 CPU 降级方案：{ex.Message}");
                }
            }
            finally
            {
                WhisperService.GlobalNativeLock.Release();
            }
        }, cancellationToken).ConfigureAwait(false);

        progress?.Report("正在测试 CPU 识别耗时（作为降级基准）…");
        long? cpuMs = null;
        string? cpuError = null;
        await Task.Run(async () =>
        {
            await WhisperService.GlobalNativeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                WhisperService.ConfigureNativeLibraryPath(preferVulkan: false);
                using var cpuFactory = WhisperFactory.FromPath(modelPath, new WhisperFactoryOptions { UseGpu = false });
                using var cpuProcessor = BuildBenchmarkProcessor(cpuFactory, language, threads);

                var swCpu = Stopwatch.StartNew();
                await DrainAsync(cpuProcessor, testAudio, cancellationToken).ConfigureAwait(false);
                swCpu.Stop();
                cpuMs = swCpu.ElapsedMilliseconds;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                cpuError = ex.Message;
            }
            finally
            {
                WhisperService.GlobalNativeLock.Release();
            }
        }, cancellationToken).ConfigureAwait(false);

        long? translationMs = null;
        string? translationNote = null;
        if (!string.IsNullOrWhiteSpace(options.Translation.Endpoint) &&
            !string.IsNullOrWhiteSpace(options.Translation.Model))
        {
            progress?.Report($"正在测试翻译模型 ({options.Translation.Model}) 响应耗时…");
            try
            {
                using var translator = new HttpTranslator(options.Translation, handler: null, () => "en");
                var swTrans = Stopwatch.StartNew();
                var zh = await translator.TranslateAsync(
                    "Good evening everyone.",
                    isPartial: true,
                    onStreamDelta: null,
                    cancellationToken).ConfigureAwait(false);
                swTrans.Stop();
                if (!string.IsNullOrWhiteSpace(zh))
                {
                    translationMs = swTrans.ElapsedMilliseconds;
                }
                else
                {
                    translationNote = translator.LastErrorMessage ?? "翻译接口未返回内容，请检查模型和服务地址。";
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                translationNote = $"翻译接口不可达：{ex.Message}";
            }
        }
        else
        {
            translationNote = "未配置翻译 Endpoint / Model";
        }

        return RecommendProfile(
            modelName,
            gpuSupported,
            gpuDeviceName,
            gpuWarmupMs,
            gpuSteadyMs,
            gpuError,
            cpuMs,
            cpuError,
            translationMs,
            translationNote);
    }

    public static SubtitlePerformanceReport RecommendProfile(
        string modelFileName,
        bool gpuSupported,
        string gpuDeviceName,
        long? gpuWarmupMs,
        long? gpuSteadyMs,
        string? gpuError,
        long? cpuMs,
        string? cpuError,
        long? translationMs,
        string? translationNote)
    {
        bool useGpu = gpuSupported &&
                      gpuSteadyMs is { } gMs &&
                      gMs <= 1100 &&
                      (cpuMs is null || gMs < cpuMs.Value);

        if (useGpu)
        {
            return new SubtitlePerformanceReport(
                modelFileName,
                gpuSupported,
                gpuDeviceName,
                gpuWarmupMs,
                gpuSteadyMs,
                gpuError,
                cpuMs,
                cpuError,
                translationMs,
                translationNote,
                ProfileGpuRealtime,
                "独显 GPU + 流式准实时方案",
                "vulkan",
                RecommendedStreamingPreview: true,
                EstimatedLatencyText: "边说边出词约 0.8 ~ 1.3 秒；话音落后 < 1 秒定稿");
        }

        if (cpuMs is <= 1200)
        {
            return new SubtitlePerformanceReport(
                modelFileName,
                gpuSupported,
                gpuDeviceName,
                gpuWarmupMs,
                gpuSteadyMs,
                gpuError,
                cpuMs,
                cpuError,
                translationMs,
                translationNote,
                ProfileCpuFast,
                "CPU 快速短句降级方案（已关闭高负载流式重算）",
                "cpu",
                RecommendedStreamingPreview: false,
                EstimatedLatencyText: "话音落后约 1.5 ~ 2.0 秒出中文字幕");
        }

        return new SubtitlePerformanceReport(
            modelFileName,
            gpuSupported,
            gpuDeviceName,
            gpuWarmupMs,
            gpuSteadyMs,
            gpuError,
            cpuMs,
            cpuError,
            translationMs,
            translationNote,
            ProfileCpuStable,
            "CPU 省资源稳定降级方案",
            "cpu",
            RecommendedStreamingPreview: false,
            EstimatedLatencyText: "话音落后约 3.0 ~ 3.5 秒出中文字幕");
    }

    public static void ApplyRecommendation(SubtitleOptions options, SubtitlePerformanceReport report)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(report);

        options.Speech.AccelerationMode = report.RecommendedBackend;
        options.Speech.StreamingPreview = report.RecommendedStreamingPreview;
        options.Speech.PerformanceProfile = report.RecommendedProfile;
        options.Speech.LastBenchmarkSummary = BuildCompactSummary(report);
        options.Translation.StreamOutput = true;

        switch (report.RecommendedProfile)
        {
            case ProfileGpuRealtime:
                options.Speech.StreamingIntervalMs = 1000;
                options.Speech.MinSpeechMs = 950;
                options.Speech.SilenceSplitMs = 260;
                options.Speech.MaxChunkMs = 3800;
                options.Speech.OverlapMs = 250;
                break;

            case ProfileCpuFast:
                options.Speech.MinSpeechMs = 1200;
                options.Speech.SilenceSplitMs = 300;
                options.Speech.MaxChunkMs = 4200;
                options.Speech.OverlapMs = 250;
                break;

            default:
                options.Speech.MinSpeechMs = 1800;
                options.Speech.SilenceSplitMs = 380;
                options.Speech.MaxChunkMs = 6000;
                options.Speech.OverlapMs = 300;
                break;
        }

        options.Normalize();
    }

    public static string BuildCompactSummary(SubtitlePerformanceReport r)
    {
        var gpuText = r.GpuSupported
            ? $"{r.GpuDeviceName} GPU={r.GpuSteadyMs}ms"
            : "无可用GPU(已降级CPU)";
        var cpuText = r.CpuMs is { } c ? $"CPU={c}ms" : "CPU失败";
        var transText = r.TranslationMs is { } t ? $"翻译={t}ms" : "翻译未通";
        return $"{r.RecommendedTitle} | {gpuText}, {cpuText}, {transText}";
    }

    public static string BuildReadableReport(SubtitlePerformanceReport r)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"测试模型：{r.ModelFileName}（测试音频 3 秒）");
        sb.AppendLine();

        if (r.GpuSupported)
        {
            sb.AppendLine($"• 显卡加速 (Vulkan)：{r.GpuDeviceName}");
            sb.AppendLine($"  首次预热 {r.GpuWarmupMs} ms，稳态识别 {r.GpuSteadyMs} ms");
        }
        else
        {
            sb.AppendLine($"• 显卡加速 (Vulkan)：不可用（{r.GpuError ?? "无可用独显/驱动"}）");
        }

        sb.AppendLine(r.CpuMs is { } cpu
            ? $"• CPU 识别耗时：{cpu} ms（降级保底）"
            : $"• CPU 识别耗时：失败（{r.CpuError}）");

        sb.AppendLine(r.TranslationMs is { } trans
            ? $"• 翻译接口耗时：{trans} ms（已开启流式吐字）"
            : $"• 翻译接口：{r.TranslationNote}");

        sb.AppendLine();
        sb.AppendLine($"▶ 推荐方案：{r.RecommendedTitle}");
        sb.AppendLine($"  后端模式：{(r.RecommendedBackend == "vulkan" ? "GPU (Vulkan)" : "CPU 降级")}");
        sb.AppendLine($"  方案 2 流式预览：{(r.RecommendedStreamingPreview ? "开启（每 ~1.0s 刷新字幕草稿）" : "关闭（避免 CPU 过载）")}");
        sb.AppendLine($"  预期延迟：{r.EstimatedLatencyText}");
        return sb.ToString();
    }

    private static string ResolveAnyAvailableModel(SubtitleOptions options)
    {
        var primary = WhisperService.ResolveModelPath(options.Speech.GetEffectiveModelPath());
        if (File.Exists(primary))
            return primary;
        var en = WhisperService.ResolveModelPath(options.Speech.ModelPath);
        if (File.Exists(en))
            return en;
        var multi = WhisperService.ResolveModelPath(options.Speech.MultilingualModelPath);
        return File.Exists(multi) ? multi : string.Empty;
    }

    private static float[] CreateBenchmarkAudio(int seconds)
    {
        int len = 16000 * seconds;
        var data = new float[len];
        for (int i = 0; i < len; i++)
            data[i] = 0.02f * MathF.Sin(2f * MathF.PI * 220f * i / 16000f);
        return data;
    }

    private static WhisperProcessor BuildBenchmarkProcessor(WhisperFactory factory, string language, int threads) =>
        factory.CreateBuilder()
            .WithLanguage(language)
            .WithThreads(threads)
            .WithNoContext()
            .WithTemperature(0.0f)
            .WithTemperatureInc(0.0f)
            .Build();

    private static async Task DrainAsync(WhisperProcessor processor, float[] samples, CancellationToken ct)
    {
        await foreach (var _ in processor.ProcessAsync(samples, ct).ConfigureAwait(false))
        {
        }
    }
}
