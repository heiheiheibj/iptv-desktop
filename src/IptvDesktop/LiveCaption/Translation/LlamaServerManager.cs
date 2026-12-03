using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace IptvDesktop.LiveCaption.Translation;

/// <summary>
/// Starts and supervises llama-server on 127.0.0.1. Prefers the bundled CUDA build when
/// a usable NVIDIA GPU is detected; otherwise falls back to the portable CPU build whose
/// ggml CPU variants are selected at runtime (safe on Broadwell/AVX2-only machines).
/// </summary>
public sealed class LlamaServerManager : IDisposable
{
    private readonly string _cpuExePath;
    private readonly string _cudaExePath;
    private readonly string _modelPath;
    private readonly int _contextSize;
    private readonly int _threads;
    private readonly bool _preferGpu;
    private readonly Func<bool> _cudaDetector;
    private readonly TimeSpan _startupTimeout;
    private readonly StringBuilder _log = new();
    private Process? _process;
    private bool _disposed;

    public LlamaServerManager(
        string cpuExePath,
        string cudaExePath,
        string modelPath,
        int contextSize = 2048,
        int threads = 0,
        bool preferGpu = true,
        TimeSpan? startupTimeout = null,
        Func<bool>? cudaDetector = null)
    {
        _cpuExePath = cpuExePath;
        _cudaExePath = cudaExePath;
        _modelPath = modelPath;
        _contextSize = contextSize;
        _threads = threads > 0 ? threads : Math.Max(1, Environment.ProcessorCount / 2);
        _preferGpu = preferGpu;
        _cudaDetector = cudaDetector ?? IsCudaAvailable;
        _startupTimeout = startupTimeout ?? TimeSpan.FromMinutes(3);
    }

    public int Port { get; private set; }
    public string BaseUrl => $"http://127.0.0.1:{Port}/";
    public bool IsRunning => _process is { HasExited: false };
    public string Log => _log.ToString();
    public bool UsingGpu { get; private set; }
    public string ActiveExecutable => UsingGpu ? _cudaExePath : _cpuExePath;

    public bool ShouldUseGpu() => _preferGpu && File.Exists(_cudaExePath) && _cudaDetector();

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (IsRunning) return;
        Port = ReserveLoopbackPort();

        if (ShouldUseGpu())
        {
            try
            {
                await StartProcessAsync(_cudaExePath, gpuLayers: 99, cancellationToken);
                UsingGpu = true;
                return;
            }
            catch (Exception ex)
            {
                lock (_log) _log.AppendLine($"CUDA start failed, falling back to CPU: {ex.Message}");
                await StopAsync(cancellationToken);
            }
        }

        if (!File.Exists(_cpuExePath))
            throw new FileNotFoundException("llama-server (CPU) missing", _cpuExePath);
        await StartProcessAsync(_cpuExePath, gpuLayers: 0, cancellationToken);
        UsingGpu = false;
    }

    private async Task StartProcessAsync(string exePath, int gpuLayers, CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = $"--host 127.0.0.1 --port {Port} --model \"{_modelPath}\" --jinja " +
                        $"-c {_contextSize} -t {_threads} -ngl {gpuLayers}",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        _process = Process.Start(psi) ?? throw new InvalidOperationException($"无法启动 {exePath}");
        _ = Task.Run(() => AppendLog(_process.StandardOutput));
        _ = Task.Run(() => AppendLog(_process.StandardError));

        using var http = new HttpClient { BaseAddress = new Uri(BaseUrl), Timeout = TimeSpan.FromSeconds(5) };
        var deadline = DateTime.UtcNow + _startupTimeout;
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_process.HasExited) throw new InvalidOperationException($"llama-server 提前退出：{_process.ExitCode}\n{Log}");
            try
            {
                using var resp = await http.GetAsync("health", cancellationToken);
                if (resp.IsSuccessStatusCode) return;
            }
            catch { }
            await Task.Delay(500, cancellationToken);
        }
        throw new TimeoutException($"llama-server 启动超时：{Log}");
    }

    private static bool IsCudaAvailable()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "nvidia-smi",
                Arguments = "--query-gpu=name --format=csv,noheader",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            if (p == null) return false;
            string output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(3000);
            return p.ExitCode == 0 && !string.IsNullOrWhiteSpace(output);
        }
        catch
        {
            return false;
        }
    }

    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (_process == null) return Task.CompletedTask;
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(5000);
            }
        }
        catch { }
        _process.Dispose();
        _process = null;
        return Task.CompletedTask;
    }

    private async Task AppendLog(StreamReader reader)
    {
        string? line;
        while ((line = await reader.ReadLineAsync()) != null)
        {
            lock (_log)
            {
                _log.AppendLine(line);
                if (_log.Length > 20000) _log.Remove(0, 10000);
            }
        }
    }

    private static int ReserveLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopAsync().GetAwaiter().GetResult();
    }
}
