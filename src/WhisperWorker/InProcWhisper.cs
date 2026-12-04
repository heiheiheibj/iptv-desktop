using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using IptvDesktop.LiveCaption.Recognition;

namespace WhisperWorker;

/// <summary>Worker 进程内的识别核心：模型常驻，按请求串行识别，不做任何释放。</summary>
internal sealed class InProcWhisper
{
    private static readonly object ModelGate = new();
    private static IntPtr _context;
    private readonly WhisperOptions _options;

    public InProcWhisper(WhisperOptions options) => _options = options;

    public void LoadModel()
    {
        lock (ModelGate)
        {
            if (_context != IntPtr.Zero) return;
            WhisperNative.Configure(_options.NativeDirectory);
            var cparams = WhisperNative.ContextDefaultParams();
            cparams.UseGpu = _options.UseGpu;
            cparams.FlashAttn = false;
            cparams.GpuDevice = 0;
            _context = WhisperNative.InitFromFile(_options.ModelPath, cparams);
            if (_context == IntPtr.Zero)
                throw new InvalidOperationException($"whisper.cpp 无法加载模型：{_options.ModelPath}");
        }
    }

    public RecognitionResult RecognizeCore(float[] audio16KMono, string? language, CancellationToken cancellationToken)
    {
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
}
