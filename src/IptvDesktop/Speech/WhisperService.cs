using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using IptvDesktop.Config;
using IptvDesktop.Services;
using Whisper.net;
using Whisper.net.LibraryLoader;
using Whisper.net.Logger;

namespace IptvDesktop.Speech;

/// <summary>
/// Manages Whisper.net inference with automatic Vulkan GPU acceleration and CPU fallback.
/// Tracks model/language/thread/backend changes and filters non-speech hallucinations.
/// </summary>
public sealed class WhisperService : IDisposable
{
    private static readonly Regex BracketHallucinationRegex = new(
        @"^(\[[^\]]*\]|\([^\)]*\)|\*[^\*]*\*|\s)+$",
        RegexOptions.Compiled);

    private static int _loggerRegistered;
    private static readonly object NativeInitLock = new();
    internal static readonly SemaphoreSlim GlobalNativeLock = new(1, 1);
    private static string? _loadedNativeVariant;

    private readonly SubtitleOptions.SpeechOptions _options;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly SemaphoreSlim _inferLock = new(1, 1);

    private WhisperFactory? _factory;
    private WhisperProcessor? _processor;
    private string? _loadedModelPath;
    private string? _loadedLanguage;
    private int _loadedThreads;
    private string? _loadedAccelMode;
    private bool _activeUsingGpu;
    private string? _lastAcceptedText;
    private volatile bool _disposed;

    public WhisperService(SubtitleOptions.SpeechOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        if (Interlocked.Exchange(ref _loggerRegistered, 1) == 0)
        {
            LogProvider.AddLogger((level, message) =>
            {
                if (string.IsNullOrWhiteSpace(message))
                    return;
                var msg = message.Trim();
                if (level == WhisperLogLevel.Error)
                    AppLog.Warn($"[WhisperNative] {msg}");
                else if (msg.Contains("vulkan", StringComparison.OrdinalIgnoreCase) ||
                         msg.Contains("device", StringComparison.OrdinalIgnoreCase) ||
                         msg.Contains("offload", StringComparison.OrdinalIgnoreCase))
                    AppLog.Info($"[WhisperNative] {msg}");
            });
        }
    }

    public bool IsLoaded => _processor is not null && !_disposed;
    public bool ActiveUsingGpu => _activeUsingGpu;
    public string ActiveBackendLabel => _activeUsingGpu ? "GPU (Vulkan)" : "CPU";

    public static bool HasAnyNativeRuntime() =>
        FindRuntimeDirectory(preferVulkan: true) is not null ||
        FindRuntimeDirectory(preferVulkan: false) is not null;

    public void ResetHistory() => _lastAcceptedText = null;

    /// <summary>检测本机是否具备可加载的 Vulkan 运行环境（支持 NVIDIA/AMD/Intel 核显与独显）。</summary>
    public static bool IsVulkanAvailable()
    {
        var vulkanDir = FindRuntimeDirectory(preferVulkan: true);
        if (vulkanDir is null)
            return false;

        if (!NativeLibrary.TryLoad("vulkan-1.dll", out var vkHandle))
            return false;

        NativeLibrary.Free(vkHandle);
        return true;
    }

    public async Task EnsureLoadedAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(WhisperService));

        var targetLang = SubtitleOptions.NormalizeLanguage(_options.Language);
        var targetModelPath = ResolveModelPath(_options.GetEffectiveModelPath());
        var targetThreads = _options.WhisperThreads;
        var targetAccel = SubtitleOptions.NormalizeAccelerationMode(_options.AccelerationMode);

        if (_processor is not null &&
            string.Equals(_loadedModelPath, targetModelPath, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(_loadedLanguage, targetLang, StringComparison.OrdinalIgnoreCase) &&
            _loadedThreads == targetThreads &&
            string.Equals(_loadedAccelMode, targetAccel, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        await _initLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(WhisperService));

            targetLang = SubtitleOptions.NormalizeLanguage(_options.Language);
            targetModelPath = ResolveModelPath(_options.GetEffectiveModelPath());
            targetThreads = _options.WhisperThreads;
            targetAccel = SubtitleOptions.NormalizeAccelerationMode(_options.AccelerationMode);

            if (_processor is not null &&
                string.Equals(_loadedModelPath, targetModelPath, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(_loadedLanguage, targetLang, StringComparison.OrdinalIgnoreCase) &&
                _loadedThreads == targetThreads &&
                string.Equals(_loadedAccelMode, targetAccel, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (!File.Exists(targetModelPath))
                throw new FileNotFoundException($"Whisper 语音模型不存在：{targetModelPath}", targetModelPath);

            await _inferLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await Task.Run(() =>
                {
                    GlobalNativeLock.Wait(cancellationToken);
                    try
                    {
                        bool wantGpu = targetAccel != "cpu";
                        bool hasVulkan = ConfigureNativeLibraryPath(preferVulkan: wantGpu);
                        bool tryGpu = wantGpu && hasVulkan;

                        try { _processor?.Dispose(); } catch { }
                        try { _factory?.Dispose(); } catch { }
                        _processor = null;
                        _factory = null;

                        bool usingGpu = false;
                        if (tryGpu)
                        {
                            try
                            {
                                _factory = WhisperFactory.FromPath(targetModelPath, new WhisperFactoryOptions { UseGpu = true });
                                _processor = BuildProcessor(_factory, targetLang, targetThreads);
                                usingGpu = true;
                            }
                            catch (Exception ex)
                            {
                                AppLog.Warn($"[Speech] GPU (Vulkan) 加载失败，自动降级 CPU：{ex.Message}");
                                try { _processor?.Dispose(); } catch { }
                                try { _factory?.Dispose(); } catch { }
                                _processor = null;
                                _factory = null;
                            }
                        }

                        if (!usingGpu)
                        {
                            ConfigureNativeLibraryPath(preferVulkan: false);
                            _factory = WhisperFactory.FromPath(targetModelPath, new WhisperFactoryOptions { UseGpu = false });
                            _processor = BuildProcessor(_factory, targetLang, targetThreads);
                        }

                        _activeUsingGpu = usingGpu;
                        _loadedModelPath = targetModelPath;
                        _loadedLanguage = targetLang;
                        _loadedThreads = targetThreads;
                        _loadedAccelMode = targetAccel;
                        _lastAcceptedText = null;
                    }
                    finally
                    {
                        GlobalNativeLock.Release();
                    }
                }, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                try { _inferLock.Release(); } catch (ObjectDisposedException) { }
            }

            AppLog.Info($"[Speech] Whisper 模型加载完成：{targetModelPath} (Language={targetLang}, Threads={targetThreads}, Backend={ActiveBackendLabel})");
        }
        finally
        {
            try { _initLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    public Task<string> RecognizeAsync(float[] pcm16kMono, CancellationToken cancellationToken = default) =>
        RecognizeAsync(pcm16kMono, isPartial: false, cancellationToken);

    public async Task<string> RecognizeAsync(float[] pcm16kMono, bool isPartial, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pcm16kMono);
        if (_disposed || pcm16kMono.Length == 0)
            return string.Empty;

        await EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
        var processor = _processor;
        if (processor is null || _disposed)
            return string.Empty;

        await _inferLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed || _processor is null)
                return string.Empty;

            string raw;
            try
            {
                raw = await RunProcessorAsync(_processor, pcm16kMono, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && _activeUsingGpu)
            {
                // GPU 运行期异常（驱动重置/显存不足等）：立即降级 CPU 重试，不中断字幕。
                AppLog.Warn($"[Speech] GPU 推理异常，自动降级 CPU 重试：{ex.Message}");
                ReloadCpuOnLockedFailure();
                raw = _processor is not null
                    ? await RunProcessorAsync(_processor, pcm16kMono, cancellationToken).ConfigureAwait(false)
                    : string.Empty;
            }

            var filtered = FilterEnglishText(raw, isPartial ? null : _lastAcceptedText);
            if (!isPartial && !string.IsNullOrEmpty(filtered))
                _lastAcceptedText = filtered;
            return filtered;
        }
        finally
        {
            _inferLock.Release();
        }
    }

    private void ReloadCpuOnLockedFailure()
    {
        if (_loadedModelPath is null || _loadedLanguage is null)
            return;
        GlobalNativeLock.Wait();
        try
        {
            try { _processor?.Dispose(); } catch { }
            try { _factory?.Dispose(); } catch { }
            _processor = null;
            _factory = null;

            ConfigureNativeLibraryPath(preferVulkan: false);
            _factory = WhisperFactory.FromPath(_loadedModelPath, new WhisperFactoryOptions { UseGpu = false });
            _processor = BuildProcessor(_factory, _loadedLanguage, _loadedThreads);
            _activeUsingGpu = false;
        }
        finally
        {
            GlobalNativeLock.Release();
        }
    }

    private static Task<string> RunProcessorAsync(
        WhisperProcessor processor,
        float[] pcm16kMono,
        CancellationToken cancellationToken)
    {
        // 专用线程跑 native 推理并降为 BelowNormal：避免 Whisper 把 CPU 占满导致播放解码掉帧。
        // 线程池线程优先级会随复用串味，用 LongRunning 独占线程；native 推理在该线程发起，
        // 即使后续 await continuation 切走，CPU 密集段已按低优先级执行。
        return Task.Factory.StartNew(
            () =>
            {
                var thread = Thread.CurrentThread;
                var original = thread.Priority;
                try
                {
                    thread.Priority = ThreadPriority.BelowNormal;
                    return RunProcessorCore(processor, pcm16kMono, cancellationToken)
                        .GetAwaiter().GetResult();
                }
                finally
                {
                    thread.Priority = original;
                }
            },
            cancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    private static async Task<string> RunProcessorCore(
        WhisperProcessor processor,
        float[] pcm16kMono,
        CancellationToken cancellationToken)
    {
        var parts = new List<string>(4);
        await GlobalNativeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await foreach (var segment in processor.ProcessAsync(pcm16kMono, cancellationToken).ConfigureAwait(false))
            {
                if (!string.IsNullOrWhiteSpace(segment.Text))
                    parts.Add(segment.Text.Trim());
            }
        }
        finally
        {
            GlobalNativeLock.Release();
        }
        return string.Join(" ", parts);
    }

    private static WhisperProcessor BuildProcessor(WhisperFactory factory, string language, int threads)
    {
        try
        {
            return BuildProcessorCore(factory, language, threads);
        }
        catch (Exception ex) when (string.Equals(language, "yue", StringComparison.OrdinalIgnoreCase))
        {
            AppLog.Warn($"[Speech] 模型不支持 yue 语言标识，自动回退 zh 粤语兼容识别：{ex.Message}");
            return BuildProcessorCore(factory, "zh", threads);
        }
    }

    private static WhisperProcessor BuildProcessorCore(WhisperFactory factory, string language, int threads) =>
        factory.CreateBuilder()
            .WithLanguage(language)
            .WithThreads(threads)
            .WithNoContext()
            .WithTemperature(0.0f)
            .WithTemperatureInc(0.0f)
            .Build();

    public static string FilterEnglishText(string? rawText, string? previousText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
            return string.Empty;

        var trimmed = Regex.Replace(rawText.Trim(), @"\s+", " ");
        if (trimmed.Length == 0)
            return string.Empty;

        if (BracketHallucinationRegex.IsMatch(trimmed))
            return string.Empty;

        int alphaNumCount = 0;
        foreach (char ch in trimmed)
        {
            if (char.IsLetterOrDigit(ch))
                alphaNumCount++;
        }

        if (alphaNumCount < 2)
            return string.Empty;

        if (!string.IsNullOrEmpty(previousText) &&
            string.Equals(trimmed, previousText.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        return trimmed;
    }

    public static string ResolveModelPath(string configuredPath)
    {
        if (string.IsNullOrWhiteSpace(configuredPath))
            configuredPath = "Models/ggml-base.en.bin";

        if (Path.IsPathRooted(configuredPath))
            return configuredPath;

        var normalized = configuredPath.Replace('/', Path.DirectorySeparatorChar);
        var inAppDir = Path.Combine(AppContext.BaseDirectory, normalized);
        if (File.Exists(inAppDir))
            return inAppDir;

        var inWorkDir = Path.Combine(Environment.CurrentDirectory, normalized);
        if (File.Exists(inWorkDir))
            return inWorkDir;

        return inAppDir;
    }

    /// <summary>
    /// 加载 Whisper 原生运行库：优先 Vulkan（若本机存在 vulkan-1.dll 且请求 GPU），否则加载纯 CPU 原生库。
    /// 返回 true 表示当前加载的是带 Vulkan 支持的运行库。
    /// </summary>
    public static bool ConfigureNativeLibraryPath(bool preferVulkan)
    {
        lock (NativeInitLock)
        {
            if (!string.IsNullOrWhiteSpace(RuntimeOptions.LibraryPath) && File.Exists(RuntimeOptions.LibraryPath))
                return string.Equals(_loadedNativeVariant, "vulkan", StringComparison.OrdinalIgnoreCase);

            if (preferVulkan && TryLoadRuntime(vulkan: true))
            {
                _loadedNativeVariant = "vulkan";
                return true;
            }

            TryLoadRuntime(vulkan: false);
            _loadedNativeVariant = "cpu";
            return false;
        }
    }

    private static bool TryLoadRuntime(bool vulkan)
    {
        var dir = FindRuntimeDirectory(vulkan);
        if (dir is null)
            return false;

        if (vulkan)
        {
            if (!NativeLibrary.TryLoad("vulkan-1.dll", out var vkHandle))
                return false;
            NativeLibrary.Free(vkHandle);
        }

        var deps = vulkan
            ? new[] { "ggml-base-whisper.dll", "ggml-cpu-whisper.dll", "ggml-vulkan-whisper.dll", "ggml-whisper.dll" }
            : new[] { "ggml-base-whisper.dll", "ggml-cpu-whisper.dll", "ggml-whisper.dll" };

        foreach (var dep in deps)
        {
            var depPath = Path.Combine(dir, dep);
            if (!File.Exists(depPath))
                continue;
            if (!NativeLibrary.TryLoad(depPath, out _))
                return false;
        }

        var whisperDll = Path.Combine(dir, "whisper.dll");
        if (!File.Exists(whisperDll) || !NativeLibrary.TryLoad(whisperDll, out _))
            return false;

        RuntimeOptions.LibraryPath = whisperDll;
        RuntimeOptions.RuntimeLibraryOrder = vulkan
            ? [RuntimeLibrary.Vulkan, RuntimeLibrary.Cpu, RuntimeLibrary.CpuNoAvx]
            : [RuntimeLibrary.Cpu, RuntimeLibrary.CpuNoAvx];
        AppLog.Info($"[Speech] Whisper 原生库路径：{whisperDll} (Vulkan={vulkan})");
        return true;
    }

    private static string? FindRuntimeDirectory(bool preferVulkan)
    {
        var candidates = preferVulkan
            ? new[]
            {
                Path.Combine(AppContext.BaseDirectory, "runtimes", "vulkan", "win-x64"),
                Path.Combine(Environment.CurrentDirectory, "runtimes", "vulkan", "win-x64")
            }
            : new[]
            {
                Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64"),
                Path.Combine(AppContext.BaseDirectory),
                Path.Combine(Environment.CurrentDirectory, "runtimes", "win-x64"),
                Path.Combine(Environment.CurrentDirectory)
            };

        foreach (var dir in candidates)
        {
            if (File.Exists(Path.Combine(dir, "whisper.dll")))
                return dir;
        }
        return null;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        var locked = GlobalNativeLock.Wait(3000);
        try
        {
            try { _processor?.Dispose(); } catch { }
            try { _factory?.Dispose(); } catch { }
        }
        finally
        {
            if (locked)
                GlobalNativeLock.Release();
        }
        _processor = null;
        _factory = null;
        _initLock.Dispose();
        _inferLock.Dispose();
    }
}
