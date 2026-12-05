using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using IptvDesktop.Config;
using IptvDesktop.Services;
using Whisper.net;
using Whisper.net.LibraryLoader;
using Whisper.net.Logger;

namespace IptvDesktop.Speech;

/// <summary>
/// Manages single-load CPU Whisper.net inference (ggml-base.en.bin, Language="en", Translate=false, NoContext=true)
/// and filters empty, punctuation-only, non-speech hallucination, and back-to-back duplicate results.
/// </summary>
public sealed class WhisperService : IDisposable
{
    private static readonly Regex BracketHallucinationRegex = new(
        @"^(\[[^\]]*\]|\([^\)]*\)|\*[^\*]*\*|\s)+$",
        RegexOptions.Compiled);

    private static int _loggerRegistered;

    private readonly SubtitleOptions.SpeechOptions _options;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly SemaphoreSlim _inferLock = new(1, 1);

    private WhisperFactory? _factory;
    private WhisperProcessor? _processor;
    private string? _loadedModelPath;
    private string? _loadedLanguage;
    private int _loadedThreads;
    private string? _lastAcceptedText;
    private volatile bool _disposed;

    public WhisperService(SubtitleOptions.SpeechOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        if (Interlocked.Exchange(ref _loggerRegistered, 1) == 0)
        {
            // 关闭底层调试日志刷屏，仅保留错误级日志。
            LogProvider.AddLogger((level, message) =>
            {
                if (level == WhisperLogLevel.Error && !string.IsNullOrWhiteSpace(message))
                    AppLog.Warn($"[WhisperNative] {message.Trim()}");
            });
        }
    }

    public bool IsLoaded => _processor is not null && !_disposed;

    public void ResetHistory() => _lastAcceptedText = null;

    public async Task EnsureLoadedAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(WhisperService));

        var targetLang = SubtitleOptions.NormalizeLanguage(_options.Language);
        var targetModelPath = ResolveModelPath(_options.GetEffectiveModelPath());
        var targetThreads = _options.WhisperThreads;

        if (_processor is not null &&
            string.Equals(_loadedModelPath, targetModelPath, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(_loadedLanguage, targetLang, StringComparison.OrdinalIgnoreCase) &&
            _loadedThreads == targetThreads)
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

            if (_processor is not null &&
                string.Equals(_loadedModelPath, targetModelPath, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(_loadedLanguage, targetLang, StringComparison.OrdinalIgnoreCase) &&
                _loadedThreads == targetThreads)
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
                    ConfigureNativeLibraryPath();

                    bool sameFactory = _factory is not null &&
                                       string.Equals(_loadedModelPath, targetModelPath, StringComparison.OrdinalIgnoreCase);

                    if (!sameFactory)
                    {
                        try { _processor?.Dispose(); } catch { }
                        try { _factory?.Dispose(); } catch { }
                        _processor = null;
                        _factory = null;

                        _factory = WhisperFactory.FromPath(targetModelPath, new WhisperFactoryOptions
                        {
                            UseGpu = false
                        });
                    }
                    else
                    {
                        try { _processor?.Dispose(); } catch { }
                        _processor = null;
                    }

                    _processor = _factory!.CreateBuilder()
                        .WithLanguage(targetLang)
                        .WithThreads(targetThreads)
                        .WithNoContext()
                        .WithTemperature(0.0f)
                        .WithTemperatureInc(0.0f)
                        .Build();

                    _loadedModelPath = targetModelPath;
                    _loadedLanguage = targetLang;
                    _loadedThreads = targetThreads;
                    _lastAcceptedText = null;
                }, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                try { _inferLock.Release(); } catch (ObjectDisposedException) { }
            }

            AppLog.Info($"[Speech] Whisper 模型加载完成：{targetModelPath} (Language={targetLang}, Threads={targetThreads}, CPU)");
        }
        finally
        {
            try { _initLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    public async Task<string> RecognizeAsync(float[] pcm16kMono, CancellationToken cancellationToken = default)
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
            if (_disposed)
                return string.Empty;

            var parts = new List<string>(4);
            await foreach (var segment in processor.ProcessAsync(pcm16kMono, cancellationToken).ConfigureAwait(false))
            {
                if (!string.IsNullOrWhiteSpace(segment.Text))
                    parts.Add(segment.Text.Trim());
            }

            var raw = string.Join(" ", parts);
            var filtered = FilterEnglishText(raw, _lastAcceptedText);
            if (!string.IsNullOrEmpty(filtered))
                _lastAcceptedText = filtered;
            return filtered;
        }
        finally
        {
            _inferLock.Release();
        }
    }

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

        // 过滤纯标点与单字符噪音（如 "."、"-"、"a"），保留 "Yes."、"No."、"Go!"、"Stop!"、"OK" 等有效短句。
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

    private static void ConfigureNativeLibraryPath()
    {
        if (!string.IsNullOrWhiteSpace(RuntimeOptions.LibraryPath) && File.Exists(RuntimeOptions.LibraryPath))
            return;

        foreach (var candidate in new[]
        {
            Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64", "whisper.dll"),
            Path.Combine(AppContext.BaseDirectory, "whisper.dll"),
            Path.Combine(Environment.CurrentDirectory, "runtimes", "win-x64", "whisper.dll"),
            Path.Combine(Environment.CurrentDirectory, "whisper.dll")
        })
        {
            if (File.Exists(candidate))
            {
                var dir = Path.GetDirectoryName(candidate);
                if (!string.IsNullOrEmpty(dir))
                {
                    foreach (var dep in new[] { "ggml-base-whisper.dll", "ggml-cpu-whisper.dll", "ggml-whisper.dll" })
                    {
                        var depPath = Path.Combine(dir, dep);
                        if (File.Exists(depPath))
                            NativeLibrary.TryLoad(depPath, out _);
                    }
                }
                RuntimeOptions.LibraryPath = candidate;
                AppLog.Info($"[Speech] Whisper 原生库路径：{candidate}");
                return;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        try { _processor?.Dispose(); } catch { }
        try { _factory?.Dispose(); } catch { }
        _processor = null;
        _factory = null;
        _initLock.Dispose();
        _inferLock.Dispose();
    }
}
