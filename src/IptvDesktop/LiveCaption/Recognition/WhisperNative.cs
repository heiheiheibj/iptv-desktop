using System.Runtime.InteropServices;
using System.Text;

namespace IptvDesktop.LiveCaption.Recognition;

/// <summary>P/Invoke bindings for whisper.cpp. Struct layout mirrors include/whisper.h exactly.</summary>
internal static class WhisperNative
{
    private static readonly object Gate = new();
    private static bool _resolverSet;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void LoadAllFromPathFn(IntPtr utf8Path);

    public static void Configure(string nativeDirectory)
    {
        lock (Gate)
        {
            if (_resolverSet) return;
            string dll = Path.Combine(nativeDirectory, "whisper.dll");
            NativeLibrary.SetDllImportResolver(typeof(WhisperNative).Assembly, (name, _, _) =>
                name == "whisper" && File.Exists(dll) ? NativeLibrary.Load(dll) : IntPtr.Zero);
            // Official b5907 binaries build ggml with GGML_BACKEND_DL: the CPU backend
            // lives in ggml-cpu-*.dll variants and is registered only by
            // ggml_backend_load_all_from_path. whisper.cpp itself never calls it
            // (only examples/cli does), so a bare whisper_init sees 0 backends and
            // aborts. Load the variants explicitly, before the first whisper_init.
            RegisterBackends(nativeDirectory, dll);
            _resolverSet = true;
        }
    }

    private static void RegisterBackends(string nativeDirectory, string whisperDll)
    {
        if (!File.Exists(whisperDll)) return;
        NativeLibrary.Load(whisperDll); // pulls ggml.dll + ggml-base.dll into the process
        string ggmlDll = Path.Combine(nativeDirectory, "ggml.dll");
        if (!File.Exists(ggmlDll)) return;
        if (!NativeLibrary.TryLoad(ggmlDll, out IntPtr ggml) ||
            !NativeLibrary.TryGetExport(ggml, "ggml_backend_load_all_from_path", out IntPtr fn))
            return;
        var loadAll = Marshal.GetDelegateForFunctionPointer<LoadAllFromPathFn>(fn);
        byte[] utf8 = Encoding.UTF8.GetBytes(nativeDirectory + "\0");
        IntPtr path = Marshal.AllocHGlobal(utf8.Length);
        try
        {
            Marshal.Copy(utf8, 0, path, utf8.Length);
            loadAll(path);
        }
        finally
        {
            Marshal.FreeHGlobal(path);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct WhisperAheads
    {
        public nuint NHeads;
        public IntPtr Heads;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct WhisperContextParams
    {
        [MarshalAs(UnmanagedType.I1)] public bool UseGpu;
        [MarshalAs(UnmanagedType.I1)] public bool FlashAttn;
        public int GpuDevice;
        [MarshalAs(UnmanagedType.I1)] public bool DtwTokenTimestamps;
        public int DtwAheadsPreset;
        public int DtwNTop;
        public WhisperAheads DtwAheads;
        public nuint DtwMemSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct WhisperVadParams
    {
        public float Threshold;
        public int MinSpeechDurationMs;
        public int MinSilenceDurationMs;
        public float MaxSpeechDurationS;
        public int SpeechPadMs;
        public float SamplesOverlap;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct WhisperFullParams
    {
        public int Strategy;
        public int NThreads;
        public int NMaxTextCtx;
        public int OffsetMs;
        public int DurationMs;
        [MarshalAs(UnmanagedType.I1)] public bool Translate;
        [MarshalAs(UnmanagedType.I1)] public bool NoContext;
        [MarshalAs(UnmanagedType.I1)] public bool NoTimestamps;
        [MarshalAs(UnmanagedType.I1)] public bool SingleSegment;
        [MarshalAs(UnmanagedType.I1)] public bool PrintSpecial;
        [MarshalAs(UnmanagedType.I1)] public bool PrintProgress;
        [MarshalAs(UnmanagedType.I1)] public bool PrintRealtime;
        [MarshalAs(UnmanagedType.I1)] public bool PrintTimestamps;
        [MarshalAs(UnmanagedType.I1)] public bool TokenTimestamps;
        public float TholdPt;
        public float TholdPtSum;
        public int MaxLen;
        [MarshalAs(UnmanagedType.I1)] public bool SplitOnWord;
        public int MaxTokens;
        [MarshalAs(UnmanagedType.I1)] public bool DebugMode;
        public int AudioCtx;
        [MarshalAs(UnmanagedType.I1)] public bool TdrzEnable;
        public IntPtr SuppressRegex;
        public IntPtr InitialPrompt;
        [MarshalAs(UnmanagedType.I1)] public bool CarryInitialPrompt;
        public IntPtr PromptTokens;
        public int PromptNToken;
        public IntPtr Language;
        [MarshalAs(UnmanagedType.I1)] public bool DetectLanguage;
        [MarshalAs(UnmanagedType.I1)] public bool SuppressBlank;
        [MarshalAs(UnmanagedType.I1)] public bool SuppressNst;
        public float Temperature;
        public float MaxInitialTs;
        public float LengthPenalty;
        public float TemperatureInc;
        public float EntropyThold;
        public float LogprobThold;
        public float NoSpeechThold;
        public int BestOf;
        public int BeamSize;
        public float BeamPatience;
        public IntPtr NewSegmentCallback;
        public IntPtr NewSegmentCallbackUserData;
        public IntPtr ProgressCallback;
        public IntPtr ProgressCallbackUserData;
        public IntPtr EncoderBeginCallback;
        public IntPtr EncoderBeginCallbackUserData;
        public IntPtr AbortCallback;
        public IntPtr AbortCallbackUserData;
        public IntPtr LogitsFilterCallback;
        public IntPtr LogitsFilterCallbackUserData;
        public IntPtr GrammarRules;
        public nuint NGrammarRules;
        public nuint IStartRule;
        public float GrammarPenalty;
        [MarshalAs(UnmanagedType.I1)] public bool Vad;
        public IntPtr VadModelPath;
        public WhisperVadParams VadParams;
    }

    [DllImport("whisper", CallingConvention = CallingConvention.Cdecl, EntryPoint = "whisper_context_default_params")]
    internal static extern WhisperContextParams ContextDefaultParams();

    [DllImport("whisper", CallingConvention = CallingConvention.Cdecl, EntryPoint = "whisper_init_from_file_with_params")]
    internal static extern IntPtr InitFromFile(string path, WhisperContextParams parameters);

    [DllImport("whisper", CallingConvention = CallingConvention.Cdecl, EntryPoint = "whisper_full_default_params")]
    internal static extern WhisperFullParams FullDefaultParams(int strategy);

    [DllImport("whisper", CallingConvention = CallingConvention.Cdecl, EntryPoint = "whisper_full")]
    internal static extern int Full(IntPtr context, WhisperFullParams parameters, float[] samples, int sampleCount);

    [DllImport("whisper", CallingConvention = CallingConvention.Cdecl, EntryPoint = "whisper_full_n_segments")]
    internal static extern int FullNSegments(IntPtr context);

    [DllImport("whisper", CallingConvention = CallingConvention.Cdecl, EntryPoint = "whisper_full_get_segment_text")]
    internal static extern IntPtr FullGetSegmentText(IntPtr context, int index);

    [DllImport("whisper", CallingConvention = CallingConvention.Cdecl, EntryPoint = "whisper_full_get_segment_t0")]
    internal static extern long FullGetSegmentT0(IntPtr context, int index);

    [DllImport("whisper", CallingConvention = CallingConvention.Cdecl, EntryPoint = "whisper_full_get_segment_t1")]
    internal static extern long FullGetSegmentT1(IntPtr context, int index);

    [DllImport("whisper", CallingConvention = CallingConvention.Cdecl, EntryPoint = "whisper_full_lang_id")]
    internal static extern int FullLangId(IntPtr context);

    [DllImport("whisper", CallingConvention = CallingConvention.Cdecl, EntryPoint = "whisper_lang_str")]
    internal static extern IntPtr LangStr(int id);

    [DllImport("whisper", CallingConvention = CallingConvention.Cdecl, EntryPoint = "whisper_free")]
    internal static extern void Free(IntPtr context);
}
