using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace IptvDesktop.LiveCaption.Recognition;

/// <summary>Loads a whisper.cpp model once and runs rolling-window recognition off the UI thread.</summary>
public sealed class WhisperService : IWhisperService
{
    private readonly WhisperOptions _options;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IntPtr _context;
    private bool _disposed;

    public WhisperService(WhisperOptions options)
    {
        _options = options;
    }

    public bool IsLoaded => _context != IntPtr.Zero;

    public void LoadModel()
    {
        if (IsLoaded || _disposed) return;
        WhisperNative.Configure(_options.NativeDirectory);
        var cparams = WhisperNative.ContextDefaultParams();
        cparams.UseGpu = _options.UseGpu;
        cparams.FlashAttn = false;
        cparams.GpuDevice = 0;
        _context = WhisperNative.InitFromFile(_options.ModelPath, cparams);
        if (_context == IntPtr.Zero)
            throw new InvalidOperationException($"whisper.cpp 无法加载模型：{_options.ModelPath}");
    }

    public async Task<RecognitionResult> RecognizeAsync(float[] audio16KMono, string? language, CancellationToken cancellationToken)
    {
        if (!IsLoaded) LoadModel();
        cancellationToken.ThrowIfCancellationRequested();
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await Task.Run(() => RecognizeCore(audio16KMono, language, cancellationToken), cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private RecognitionResult RecognizeCore(float[] audio16KMono, string? language, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var p = WhisperNative.FullDefaultParams(0);
        p.NThreads = _options.Threads > 0 ? _options.Threads : Math.Max(1, Environment.ProcessorCount / 2);
        p.Translate = false;
        p.NoContext = true;
        p.NoTimestamps = false;
        p.SingleSegment = false;
        p.PrintProgress = false;
        p.PrintRealtime = false;
        p.PrintTimestamps = false;
        p.TokenTimestamps = false;
        p.NMaxTextCtx = -1;
        p.DetectLanguage = string.IsNullOrWhiteSpace(language) || language.Equals("auto", StringComparison.OrdinalIgnoreCase);

        IntPtr langPtr = IntPtr.Zero;
        if (!p.DetectLanguage)
            langPtr = Marshal.StringToCoTaskMemUTF8(language);
        p.Language = langPtr;

        var sw = Stopwatch.StartNew();
        int code;
        try
        {
            code = WhisperNative.Full(_context, p, audio16KMono, audio16KMono.Length);
        }
        finally
        {
            if (langPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(langPtr);
        }
        sw.Stop();
        if (code != 0) throw new InvalidOperationException($"whisper_full 失败，错误码 {code}");
        cancellationToken.ThrowIfCancellationRequested();

        var text = new StringBuilder();
        int count = WhisperNative.FullNSegments(_context);
        long start = 0, end = 0;
        for (int i = 0; i < count; i++)
        {
            IntPtr ptr = WhisperNative.FullGetSegmentText(_context, i);
            text.Append(ptr == IntPtr.Zero ? "" : Marshal.PtrToStringUTF8(ptr));
            if (i == 0) start = WhisperNative.FullGetSegmentT0(_context, i) * 10;
            end = WhisperNative.FullGetSegmentT1(_context, i) * 10;
        }

        int langId = WhisperNative.FullLangId(_context);
        IntPtr langName = WhisperNative.LangStr(langId);
        return new RecognitionResult
        {
            Language = langName == IntPtr.Zero ? "" : Marshal.PtrToStringUTF8(langName) ?? "",
            Text = text.ToString().Trim(),
            StartTimestamp = start,
            EndTimestamp = end,
            ElapsedMilliseconds = sw.ElapsedMilliseconds,
            IsFinal = true,
        };
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_context != IntPtr.Zero)
        {
            WhisperNative.Free(_context);
            _context = IntPtr.Zero;
        }
        _gate.Dispose();
    }
}
