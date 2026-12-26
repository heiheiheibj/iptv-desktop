using IptvDesktop.Services;

namespace IptvDesktop.Config;

public sealed class SubtitleOptions
{
    public const int CurrentSchemaVersion = 3;

    /// <summary>配置架构版本号：缺省为 0（旧版缓存），加载迁移并 Normalize 后升级为 CurrentSchemaVersion。</summary>
    public int SchemaVersion { get; set; }
    public AudioOptions Audio { get; set; } = new();
    /// <summary>播放器视频解码设置（硬件解码 / 反交错），与字幕配置一并持久化。</summary>
    public VideoOptions Video { get; set; } = new();
    public SpeechOptions Speech { get; set; } = new();
    public TranslationOptions Translation { get; set; } = new();
    public SubtitleDisplayOptions Subtitle { get; set; } = new();

    public sealed class AudioOptions
    {
        public int SampleRate { get; set; } = 48000;
        public int Channels { get; set; } = 2;
        public int TargetBufferMs { get; set; } = 180;
        public int MaxBufferMs { get; set; } = 900;
        public int AudioSyncOffsetMs { get; set; } = 0;
        public int SubtitleOffsetMs { get; set; } = 0;
        public bool ExportDebugWav { get; set; } = false;
        public int DebugWavSeconds { get; set; } = 15;
    }

    public sealed class VideoOptions
    {
        /// <summary>硬件解码：auto（LibVLC 默认自动）/ d3d11va / dxva2 / none（强制软解）。</summary>
        public string HardwareDecoding { get; set; } = "auto";
        /// <summary>反交错：auto / on / off。</summary>
        public string Deinterlace { get; set; } = "auto";
        /// <summary>多码率 HLS 自适应画质上限：auto（不限）/ 1080 / 720 / 480。</summary>
        public string MaxAdaptiveResolution { get; set; } = "auto";
    }

    public sealed class SpeechOptions
    {
        /// <summary>总开关：首次自检不走字幕或硬件不兼容时置为 false，保障纯无字幕稳定播放。</summary>
        public bool Enabled { get; set; } = true;
        public string Language { get; set; } = "en";
        public string ModelPath { get; set; } = "Models/ggml-base.en.bin";
        public string MultilingualModelPath { get; set; } = "Models/ggml-small.bin";
        public string CantoneseModelPath { get; set; } = "Models/ggml-small-cantonese.bin";
        /// <summary>加速后端：auto（优先独显/Vulkan，失败降级 CPU）/ vulkan / cpu。</summary>
        public string AccelerationMode { get; set; } = "auto";
        public int WhisperThreads { get; set; } = Math.Clamp(Environment.ProcessorCount / 4, 4, 6);
        public float RmsSpeechThreshold { get; set; } = 0.015f;
        public int MinSpeechMs { get; set; } = 1800;
        public int SilenceSplitMs { get; set; } = 380;
        public int MaxChunkMs { get; set; } = 6000;
        public int OverlapMs { get; set; } = 300;
        public int MaxQueuedChunks { get; set; } = 2;
        /// <summary>方案 2：流式边说边识别预览（建议仅在 GPU 或高速设备下开启）。</summary>
        public bool StreamingPreview { get; set; } = false;
        /// <summary>流式预览间隔（毫秒）：说话期间每隔该时长增量刷新一次草稿字幕。</summary>
        public int StreamingIntervalMs { get; set; } = 1000;
        /// <summary>最近一次性能检查推荐的方案标识（gpu-realtime / cpu-fast / cpu-stable）。</summary>
        public string PerformanceProfile { get; set; } = string.Empty;
        /// <summary>最近一次性能检查结果摘要，便于在设置页回看。</summary>
        public string LastBenchmarkSummary { get; set; } = string.Empty;

        public string GetEffectiveModelPath()
        {
            var lang = NormalizeLanguage(Language);
            if (string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase))
            {
                var enPath = ResolveModelCandidate(ModelPath);
                if (File.Exists(enPath))
                    return ModelPath;
                var multiPath = ResolveModelCandidate(MultilingualModelPath);
                if (File.Exists(multiPath))
                    return MultilingualModelPath;
                return ModelPath;
            }
            if (string.Equals(lang, "yue", StringComparison.OrdinalIgnoreCase))
            {
                var yuePath = ResolveModelCandidate(CantoneseModelPath);
                if (File.Exists(yuePath))
                    return CantoneseModelPath;
                return MultilingualModelPath;
            }
            return MultilingualModelPath;
        }
    }

    /// <summary>检查本地是否存在任意字幕识别模型文件及 Whisper 原生运行库（不依赖启用开关）。</summary>
    public static bool HasSubtitleAssets(SubtitleOptions? options = null)
    {
        options ??= new SubtitleOptions();
        var hasModel = File.Exists(ResolveModelCandidate(options.Speech.ModelPath)) ||
                       File.Exists(ResolveModelCandidate(options.Speech.MultilingualModelPath)) ||
                       File.Exists(ResolveModelCandidate(options.Speech.CantoneseModelPath));
        return hasModel && IptvDesktop.Speech.WhisperService.HasAnyNativeRuntime();
    }

    public static bool IsSubtitleFeatureAvailable(SubtitleOptions? options = null)
    {
        options ??= new SubtitleOptions();
        return options.Speech.Enabled && HasSubtitleAssets(options);
    }

    public static bool HasModelForLanguage(SubtitleOptions options, string? language)
    {
        ArgumentNullException.ThrowIfNull(options);
        var norm = NormalizeLanguage(language);
        if (norm == "en")
            return File.Exists(ResolveModelCandidate(options.Speech.ModelPath)) ||
                   File.Exists(ResolveModelCandidate(options.Speech.MultilingualModelPath));
        if (norm == "yue")
            return File.Exists(ResolveModelCandidate(options.Speech.CantoneseModelPath)) ||
                   File.Exists(ResolveModelCandidate(options.Speech.MultilingualModelPath));

        return File.Exists(ResolveModelCandidate(options.Speech.MultilingualModelPath));
    }

    public static string ResolveModelCandidate(string configuredPath)
    {
        if (string.IsNullOrWhiteSpace(configuredPath))
            return string.Empty;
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

    public static string NormalizeLanguage(string? language) =>
        language?.Trim().ToLowerInvariant() switch
        {
            "ja" or "jp" or "japanese" => "ja",
            "ko" or "kr" or "korean" => "ko",
            "yue" or "cantonese" or "hk" => "yue",
            _ => "en"
        };

    public static string GetLanguageDisplayName(string? language) =>
        NormalizeLanguage(language) switch
        {
            "ja" => "日语",
            "ko" => "韩语",
            "yue" => "粤语",
            _ => "英文"
        };

    public static string NormalizeHardwareDecoding(string? mode) =>
        mode?.Trim().ToLowerInvariant() switch
        {
            "d3d11va" or "d3d11" => "d3d11va",
            "dxva2" => "dxva2",
            "none" or "off" or "disabled" => "none",
            _ => "auto"
        };

    public static string NormalizeDeinterlace(string? mode) =>
        mode?.Trim().ToLowerInvariant() switch
        {
            "on" or "yes" or "true" => "on",
            "off" or "no" or "false" => "off",
            _ => "auto"
        };

    public static string NormalizeMaxAdaptiveResolution(string? mode) =>
        mode?.Trim().ToLowerInvariant() switch
        {
            "1080" or "1080p" or "fhd" => "1080",
            "720" or "720p" or "hd" => "720",
            "480" or "480p" or "sd" or "low" => "480",
            _ => "auto"
        };

    public static string NormalizeAccelerationMode(string? mode) =>
        mode?.Trim().ToLowerInvariant() switch
        {
            "vulkan" or "gpu" => "vulkan",
            "cpu" => "cpu",
            _ => "auto"
        };

    public sealed class TranslationOptions
    {
        // 老配置只保存了地址。仅将本地 11434 端口自动识别为 Ollama。
        public string Protocol { get; set; } = string.Empty;
        public string Endpoint { get; set; } = string.Empty;
        public string ApiKey { get; set; } = string.Empty;
        public string Model { get; set; } = string.Empty;
        public int TimeoutSeconds { get; set; } = 10;
        public string TargetLanguage { get; set; } = "简体中文";
        /// <summary>翻译采样温度（0~1，越低越稳定）。</summary>
        public double Temperature { get; set; } = 0.2;
        /// <summary>翻译最大输出 token 数。</summary>
        public int MaxTokens { get; set; } = 160;
        /// <summary>启用 SSE 流式翻译输出，首字到达即增量刷新字幕。</summary>
        public bool StreamOutput { get; set; } = true;
    }

    public sealed class SubtitleDisplayOptions
    {
        public string FontFamily { get; set; } = "Microsoft YaHei";
        public int FontSize { get; set; } = 24;
        public string TextColor { get; set; } = "White";
        public double BackgroundOpacity { get; set; } = 0.70;
        public int MinDisplayMs { get; set; } = 2500;
        public int MaxDisplayMs { get; set; } = 6000;
        public int MaxLines { get; set; } = 2;
        public bool ClickThrough { get; set; } = true;
        public bool ShowBilingual { get; set; } = false;
        /// <summary>录制外挂 SRT 每条字幕的停留时长（毫秒），默认 4 秒。</summary>
        public int SrtHoldMs { get; set; } = 4000;
    }

    public void Normalize()
    {
        if (SchemaVersion <= 0)
            SchemaVersion = CurrentSchemaVersion;
        Audio ??= new AudioOptions();
        Video ??= new VideoOptions();
        Speech ??= new SpeechOptions();
        Translation ??= new TranslationOptions();
        Subtitle ??= new SubtitleDisplayOptions();

        Audio.SampleRate = 48000;
        Audio.Channels = 2;
        Audio.TargetBufferMs = Math.Clamp(Audio.TargetBufferMs, 80, 300);
        Audio.MaxBufferMs = Math.Clamp(Audio.MaxBufferMs, Math.Max(Audio.TargetBufferMs + 200, 600), 2500);
        Audio.AudioSyncOffsetMs = Math.Clamp(Audio.AudioSyncOffsetMs, -5000, 5000);
        Audio.DebugWavSeconds = Math.Clamp(Audio.DebugWavSeconds, 3, 60);

        Speech.Language = NormalizeLanguage(Speech.Language);
        Speech.AccelerationMode = NormalizeAccelerationMode(Speech.AccelerationMode);
        Speech.WhisperThreads = Math.Clamp(Speech.WhisperThreads, 1, Math.Max(1, Environment.ProcessorCount));
        Speech.RmsSpeechThreshold = Math.Clamp(Speech.RmsSpeechThreshold, 0.001f, 0.5f);
        Speech.MinSpeechMs = Math.Clamp(Speech.MinSpeechMs, 500, 5000);
        Speech.SilenceSplitMs = Math.Clamp(Speech.SilenceSplitMs, 150, 2000);
        Speech.MaxChunkMs = Math.Clamp(Speech.MaxChunkMs, 2500, 15000);
        Speech.OverlapMs = Math.Clamp(Speech.OverlapMs, 0, 1000);
        Speech.MaxQueuedChunks = Math.Clamp(Speech.MaxQueuedChunks, 1, 4);
        Speech.StreamingIntervalMs = Math.Clamp(Speech.StreamingIntervalMs, 600, 3000);
        if (string.IsNullOrWhiteSpace(Speech.ModelPath))
            Speech.ModelPath = "Models/ggml-base.en.bin";
        if (string.IsNullOrWhiteSpace(Speech.MultilingualModelPath))
            Speech.MultilingualModelPath = "Models/ggml-small.bin";
        if (string.IsNullOrWhiteSpace(Speech.CantoneseModelPath))
            Speech.CantoneseModelPath = "Models/ggml-small-cantonese.bin";

        Video.HardwareDecoding = NormalizeHardwareDecoding(Video.HardwareDecoding);
        Video.Deinterlace = NormalizeDeinterlace(Video.Deinterlace);
        Video.MaxAdaptiveResolution = NormalizeMaxAdaptiveResolution(Video.MaxAdaptiveResolution);

        Translation.Protocol = TranslationProtocol.Resolve(Translation);
        Translation.TimeoutSeconds = Math.Clamp(Translation.TimeoutSeconds, 2, 60);
        Translation.Temperature = Math.Clamp(Translation.Temperature, 0, 1);
        Translation.MaxTokens = Math.Clamp(Translation.MaxTokens, 32, 1024);
        if (string.IsNullOrWhiteSpace(Translation.TargetLanguage))
            Translation.TargetLanguage = "简体中文";
        if (Translation.Protocol == TranslationProtocol.Ollama)
        {
            if (string.IsNullOrWhiteSpace(Translation.Endpoint))
                Translation.Endpoint = TranslationProtocol.DefaultEndpoint(TranslationProtocol.Ollama);
            if (string.IsNullOrWhiteSpace(Translation.Model))
                Translation.Model = TranslationProtocol.DefaultOllamaModel;
        }

        if (string.IsNullOrWhiteSpace(Subtitle.FontFamily))
            Subtitle.FontFamily = "Microsoft YaHei";
        Subtitle.FontSize = Math.Clamp(Subtitle.FontSize, 14, 48);
        Subtitle.BackgroundOpacity = Math.Clamp(Subtitle.BackgroundOpacity, 0.2, 0.95);
        Subtitle.MinDisplayMs = Math.Clamp(Subtitle.MinDisplayMs, 1000, 10000);
        Subtitle.MaxDisplayMs = Math.Clamp(Subtitle.MaxDisplayMs, Subtitle.MinDisplayMs, 15000);
        Subtitle.MaxLines = Math.Clamp(Subtitle.MaxLines, 1, 4);
        Subtitle.SrtHoldMs = Math.Clamp(Subtitle.SrtHoldMs, 1000, 15000);
    }

    /// <summary>
    /// 从旧版缓存迁移新增/调优默认项，同时完整保留用户已修改的 Endpoint、Model、语种、字号、音画偏移等配置。
    /// </summary>
    public static bool MigrateFromTemplate(SubtitleOptions cached, SubtitleOptions template)
    {
        ArgumentNullException.ThrowIfNull(cached);
        ArgumentNullException.ThrowIfNull(template);

        if (cached.SchemaVersion >= CurrentSchemaVersion)
            return false;

        int fromVersion = cached.SchemaVersion;
        cached.Audio ??= new AudioOptions();
        cached.Video ??= new VideoOptions();
        cached.Speech ??= new SpeechOptions();
        cached.Translation ??= new TranslationOptions();
        cached.Subtitle ??= new SubtitleDisplayOptions();

        if (fromVersion < 2)
        {
            if (cached.Audio.TargetBufferMs < 150)
                cached.Audio.TargetBufferMs = template.Audio.TargetBufferMs;
            if (cached.Audio.MaxBufferMs <= 600)
                cached.Audio.MaxBufferMs = template.Audio.MaxBufferMs;
            if (string.IsNullOrWhiteSpace(cached.Speech.ModelPath))
                cached.Speech.ModelPath = template.Speech.ModelPath;
            if (string.IsNullOrWhiteSpace(cached.Speech.MultilingualModelPath))
                cached.Speech.MultilingualModelPath = template.Speech.MultilingualModelPath;
            if (string.IsNullOrWhiteSpace(cached.Speech.CantoneseModelPath))
                cached.Speech.CantoneseModelPath = template.Speech.CantoneseModelPath;
            if (string.IsNullOrWhiteSpace(cached.Translation.TargetLanguage))
                cached.Translation.TargetLanguage = template.Translation.TargetLanguage;
        }

        cached.SchemaVersion = CurrentSchemaVersion;
        cached.Normalize();
        return true;
    }
}

public static class SubtitleOptionsStore
{
    private const string CacheFileName = "subtitle.json";
    private static readonly object Gate = new();

    public static SubtitleOptions Load() => Load(CacheFileName);

    internal static SubtitleOptions Load(string cacheFileName)
    {
        lock (Gate)
        {
            var template = LoadTemplateOrDefaults();
            var cached = CacheStore.ReadJson<SubtitleOptions>(cacheFileName);
            if (cached is not null)
            {
                cached.Translation ??= new();
                var storedKey = cached.Translation.ApiKey;
                bool hadPlaintextKey = !string.IsNullOrWhiteSpace(storedKey) && !SecretProtector.IsProtected(storedKey);
                cached.Translation.ApiKey = SecretProtector.Unprotect(storedKey);

                int oldSchema = cached.SchemaVersion;
                bool migrated = SubtitleOptions.MigrateFromTemplate(cached, template);
                cached.Normalize();
                if (migrated || hadPlaintextKey)
                {
                    if (migrated)
                        AppLog.Info($"[Config] 字幕配置已从 SchemaVersion v{oldSchema} 迁移至 v{cached.SchemaVersion}（保留用户自定义项）");
                    if (hadPlaintextKey)
                        AppLog.Info("[Config] 已将本地字幕配置中的明文 API Key 自动迁移为 DPAPI 加密存储。");
                    CacheStore.WriteJson(cacheFileName, CloneWithProtectedSecrets(cached));
                }
                return cached;
            }

            if (!string.IsNullOrWhiteSpace(template.Translation.ApiKey))
                template.Translation.ApiKey = SecretProtector.Unprotect(template.Translation.ApiKey);
            return template;
        }
    }

    private static SubtitleOptions LoadTemplateOrDefaults()
    {
        var bundledPath = Path.Combine(AppContext.BaseDirectory, "Config", CacheFileName);
        if (File.Exists(bundledPath))
        {
            try
            {
                var json = File.ReadAllText(bundledPath);
                var fromTemplate = System.Text.Json.JsonSerializer.Deserialize<SubtitleOptions>(
                    json,
                    new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (fromTemplate is not null)
                {
                    fromTemplate.Normalize();
                    return fromTemplate;
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn($"读取默认字幕配置模板失败：{ex.Message}");
            }
        }

        var defaults = new SubtitleOptions();
        defaults.Normalize();
        return defaults;
    }

    public static void Save(SubtitleOptions options) => Save(options, CacheFileName);

    internal static void Save(SubtitleOptions options, string cacheFileName)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Normalize();
        lock (Gate)
        {
            CacheStore.WriteJson(cacheFileName, CloneWithProtectedSecrets(options));
        }
    }

    private static SubtitleOptions CloneWithProtectedSecrets(SubtitleOptions source)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(source);
        var clone = System.Text.Json.JsonSerializer.Deserialize<SubtitleOptions>(json) ?? new SubtitleOptions();
        clone.Translation.ApiKey = SecretProtector.Protect(source.Translation.ApiKey);
        return clone;
    }
}
