using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using IptvDesktop.LiveCaption.Infrastructure;

namespace IptvDesktop.LiveCaption.Recognition;

/// <summary>
/// whisper 隔离进程客户端：模型运行在独立 WhisperWorker.exe 中，主程序只走命名管道。
/// worker 崩溃/无响应只影响字幕，主程序自动重启 worker，绝不因原生层崩溃而退出。
/// worker 生命周期：首次 LoadModel 启动 → 开关字幕【不释放，进程级复用】→
/// 仅主程序退出（Shutdown）或 worker 30 秒无响应时释放/重启。
/// </summary>
public sealed class WhisperProcessService : IWhisperService
{
    private const int ResponseTimeoutMs = 30_000;  // 识别请求 30 秒无响应 → 重启 worker
    private const int PipeConnectTimeoutMs = 60_000; // 模型加载实测数秒，60 秒足够；不能让 UI 干等 3 分钟

    // 进程级共享：开关字幕会创建/释放 LiveCaptionService，但 worker 必须常驻复用。
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly object Sync = new();
    private static string _pipeName = "";
    private static Process? _process;
    private static NamedPipeClientStream? _pipe;
    private static bool _starting;
    private static bool _shutdown;
    private static int _nextRequestId;
    private static WhisperOptions? _sharedOptions;

    private bool _disposed;

    public WhisperProcessService(WhisperOptions options) => _sharedOptions = options;

    public bool IsLoaded => _process is { HasExited: false };

    public void LoadModel() => StartWorker();

    /// <summary>主程序退出时调用：终止常驻 worker。开关字幕绝不调用这里。</summary>
    public static void Shutdown()
    {
        lock (Sync)
        {
            _shutdown = true;
            CloseWorkerNoLock();
        }
    }

    public async Task<RecognitionResult> RecognizeAsync(float[] audio16KMono, string? language, CancellationToken cancellationToken)
    {
        if (_disposed || _shutdown) throw new ObjectDisposedException(nameof(WhisperProcessService));
        await Gate.WaitAsync(cancellationToken);
        try
        {
            // worker 若已挂/管道断开，自动重启后重试一次。
            for (int attempt = 0; attempt < 2; attempt++)
            {
                EnsureWorker();
                try
                {
                    return await RecognizeCoreAsync(audio16KMono, language, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException && attempt == 0)
                {
                    CaptionLog.Warn($"whisper worker 异常，重启后重试：{ex.Message}");
                    RestartWorker();
                }
            }
            throw new InvalidOperationException("whisper worker 连续两次失败");
        }
        finally
        {
            Gate.Release();
        }
    }

    private async Task<RecognitionResult> RecognizeCoreAsync(float[] samples, string? language, CancellationToken cancellationToken)
    {
        var pipe = _pipe ?? throw new InvalidOperationException("whisper worker 未连接");

        int requestId = Interlocked.Increment(ref _nextRequestId);
        var header = new { id = requestId, language };
        var json = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(header));
        int payloadLen = 4 + json.Length + samples.Length * 4;
        var packet = new byte[8 + payloadLen];
        // [4B magic][4B payloadLen]
        Encoding.ASCII.GetBytes("WRSP").CopyTo(packet, 0);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(4), payloadLen);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(8), json.Length);
        json.CopyTo(packet, 12);
        Buffer.BlockCopy(samples, 0, packet, 12 + json.Length, samples.Length * 4);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(ResponseTimeoutMs);
        try
        {
            await pipe.WriteAsync(packet.AsMemory(), cts.Token);
            await pipe.FlushAsync(cts.Token);

            var lenBuf = new byte[4];
            await ReadExactAsync(pipe, lenBuf, cts.Token);
            int len = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
            if (len <= 0 || len > 1024 * 1024) throw new InvalidOperationException($"worker 响应长度非法：{len}");
            var respBuf = new byte[len];
            await ReadExactAsync(pipe, respBuf, cts.Token);
            using var doc = JsonDocument.Parse(respBuf);
            var root = doc.RootElement;
            if (root.TryGetProperty("id", out var rid) && rid.GetInt32() != requestId)
                throw new InvalidOperationException($"worker 响应序号错位（期望 {requestId}，收到 {rid.GetInt32()}）");
            if (!root.TryGetProperty("ok", out var ok) || !ok.GetBoolean())
            {
                string error = root.TryGetProperty("error", out var e) ? e.GetString() ?? "未知错误" : "未知错误";
                throw new InvalidOperationException($"worker 识别失败：{error}");
            }
            return new RecognitionResult
            {
                Language = root.TryGetProperty("language", out var l) ? l.GetString() ?? "" : "",
                Text = root.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "",
                ElapsedMilliseconds = root.TryGetProperty("elapsed", out var ms) ? ms.GetInt64() : 0,
                IsFinal = true,
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // 30 秒无响应（非调用方取消）→ 超时，交由上层重启 worker 后重试
            throw new TimeoutException("whisper worker 30 秒无响应");
        }
    }

    private static async Task ReadExactAsync(Stream stream, byte[] buffer, CancellationToken token)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), token);
            if (read <= 0) throw new EndOfStreamException("worker 管道已断开");
            offset += read;
        }
    }

    private static void EnsureWorker()
    {
        lock (Sync)
        {
            if (_shutdown) throw new ObjectDisposedException(nameof(WhisperProcessService));
            if (_process is { HasExited: false } && _pipe?.IsConnected == true) return;
            StartWorker();
        }
    }

    private static void StartWorker()
    {
        lock (Sync)
        {
            if (_shutdown || _starting) return;
            if (_process is { HasExited: false } && _pipe?.IsConnected == true) return;
            _starting = true;
            try
            {
                CloseWorkerNoLock();
                _pipeName = "iptv-whisper-" + Guid.NewGuid().ToString("N");
                string exe = FindWorkerExe();
                var psi = new ProcessStartInfo
                {
                    FileName = exe,
                    // worker 启动即加载模型，加载完才建管道；路径用引号防空格。
                    Arguments = $"\"{_pipeName}\" \"{_sharedOptions?.ModelPath}\" \"{_sharedOptions?.NativeDirectory}\" " +
                                $"{_sharedOptions?.Threads ?? 0} {(_sharedOptions?.UseGpu == true ? "true" : "false")}",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    // 绝不 RedirectStandardError 而不读取：模型加载诊断输出填满 4KB 管道
                    // 会让 worker 阻塞在写 stderr，永远建不了管道 → 主程序假死 10 分钟。
                    RedirectStandardError = false,
                };
                var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 whisper worker 进程");
                proc.EnableRaisingEvents = true;
                proc.Exited += (_, _) => { lock (Sync) { _process = null; _pipe = null; } };
                _process = proc;

                var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                using var connectCts = new CancellationTokenSource(PipeConnectTimeoutMs);
                try
                {
                    pipe.ConnectAsync(connectCts.Token).GetAwaiter().GetResult();
                }
                catch
                {
                    pipe.Dispose();
                    if (proc.HasExited)
                        throw new InvalidOperationException($"whisper worker 启动失败（进程退出码 {proc.ExitCode}），请检查模型/Native 路径");
                    throw;
                }
                _pipe = pipe;
            }
            catch (Exception ex)
            {
                CaptionLog.Error($"启动 whisper worker 失败：{ex}");
                CloseWorkerNoLock();
                throw;
            }
            finally
            {
                _starting = false;
            }
        }
    }

    private static void RestartWorker()
    {
        lock (Sync)
        {
            CloseWorkerNoLock();
            StartWorker();
        }
    }

    private static void CloseWorkerNoLock()
    {
        try { _pipe?.Dispose(); } catch { }
        _pipe = null;
        var proc = _process;
        _process = null;
        if (proc is not null && !proc.HasExited)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            try { proc.WaitForExit(2000); } catch { }
        }
        proc?.Dispose();
    }

    private static string FindWorkerExe()
    {
        string baseDir = AppContext.BaseDirectory;
        string? overrideDir = Environment.GetEnvironmentVariable("IPTV_WHISPER_WORKER_DIR");
        var dirs = new List<string> { baseDir, Path.Combine(baseDir, "worker") };
        if (!string.IsNullOrWhiteSpace(overrideDir))
        {
            dirs.Insert(0, overrideDir);
            dirs.Insert(1, Path.Combine(overrideDir, "worker"));
        }
        // 开发/测试场景：探针从 tools 子目录运行，向上找仓库发布目录。
        var walk = new DirectoryInfo(baseDir);
        for (int i = 0; i < 5 && walk is not null; i++, walk = walk.Parent)
            dirs.Add(Path.Combine(walk.FullName, "publish", "app"));
        string[] candidates = dirs.Select(d => Path.Combine(d, "WhisperWorker.exe")).ToArray();
        foreach (var path in candidates)
            if (File.Exists(path)) return path;
        throw new FileNotFoundException("找不到 WhisperWorker.exe，请确认已随程序发布", candidates[0]);
    }

    public void Dispose()
    {
        // 开关字幕只释放 LiveCaptionService，【绝不】终止 worker；
        // 常驻 worker 只在主程序退出时由 Shutdown() 终止。
        _disposed = true;
    }
}
