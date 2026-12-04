using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace IptvDesktop.LiveCaption.Recognition;

/// <summary>
/// whisper.cpp 模型进程级常驻：只加载一次，从不 free。
/// 所有历史崩溃都发生在关闭字幕时 whisper_free 与 whisper_full 并发（use-after-free）；
/// 既然原生释放无法安全地与在飞识别协调，干脆不释放，由进程退出时系统回收内存。
/// 代价是常驻约 600MB 内存，换来的是"开关字幕永不崩"和再次开启秒开。
/// </summary>
public sealed class WhisperService : IWhisperService
{
    private static readonly object ModelGate = new();
    private static readonly SemaphoreSlim RecGate = new(1, 1);
    private static IntPtr _sharedContext;

    private readonly WhisperOptions _options;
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
        lock (ModelGate)
        {
            if (_sharedContext != IntPtr.Zero)
            {
                _context = _sharedContext;
                return;
            }
            WhisperNative.Configure(_options.NativeDirectory);
            var cparams = WhisperNative.ContextDefaultParams();
            cparams.UseGpu = _options.UseGpu;
            cparams.FlashAttn = false;
            cparams.GpuDevice = 0;
            _context = WhisperNative.InitFromFile(_options.ModelPath, cparams);
            if (_context == IntPtr.Zero)
                throw new InvalidOperationException($"whisper.cpp 无法加载模型：{_options.ModelPath}");
            _sharedContext = _context; // 常驻，绝不 Free
        }
    }

    public async Task<RecognitionResult> RecognizeAsync(float[] audio16KMono, string? language, CancellationToken cancellationToken)
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(WhisperService));
        if (!IsLoaded) LoadModel();
        cancellationToken.ThrowIfCancellationRequested();
        await RecGate.WaitAsync(cancellationToken);
        try
        {
            return await Task.Run(() => RecognizeCore(audio16KMono, language, cancellationToken), cancellationToken);
        }
        finally
        {
            RecGate.Release();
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
        // 不释放模型：_sharedContext 进程级常驻，任何 free 都可能与在飞 whisper_full 撞车。
        // 这里只标记本实例不再接受新识别；已加载的上下文留给下次开启字幕复用。
        _disposed = true;
    }
}
