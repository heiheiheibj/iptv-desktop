using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace LiveCaptionP0Probe;

internal static class Program
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private static async Task<int> Main(string[] args)
    {
        string root = FindRoot();
        string modelArg = args.Length > 0 ? args[0] : Path.Combine(root, "Models", "translation", "Hy-MT3-1.8B-Q4_K_M.gguf");
        string serverExe = Path.Combine(root, "Native", "llama", "build", "bin", "Release", "llama-server.exe");
        string evidence = Path.Combine(root, "docs", "LiveCaption", "evidence", "P0");
        Directory.CreateDirectory(evidence);

        if (!File.Exists(modelArg))
        {
            await Console.Error.WriteLineAsync($"模型文件不存在：{modelArg}\n请将 Hy-MT3 GGUF 放入 Models/translation/ 后重试。");
            return 2;
        }
        if (!File.Exists(serverExe))
        {
            await Console.Error.WriteLineAsync($"llama-server 不存在：{serverExe}\n请先构建 llama.cpp。");
            return 3;
        }

        int port = ReserveLoopbackPort();
        var psi = new ProcessStartInfo
        {
            FileName = serverExe,
            Arguments = $"--model \"{modelArg}\" --host 127.0.0.1 --port {port} --jinja -c 2048 -ngl 0 -t {Math.Max(1, Environment.ProcessorCount / 2)}",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        var report = new ProbeReport
        {
            Model = Path.GetFileName(modelArg),
            Server = serverExe,
            Port = port,
            StartedUtc = DateTime.UtcNow,
            PromptTemplate = "将以下文本翻译为简体中文，注意只需要输出翻译后的结果，不要额外解释：\n\n{source_text}",
            Inference = new() { Temperature = 0.7, TopP = 0.6, TopK = 20, RepeatPenalty = 1.05, MaxTokens = 128 },
        };

        Process? server = null;
        try
        {
            server = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 llama-server");
            _ = Task.Run(() => server.StandardOutput.ReadToEnd());
            _ = Task.Run(() => server.StandardError.ReadToEnd());

            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/"), Timeout = TimeSpan.FromMinutes(5) };
            bool healthy = await WaitForHealthAsync(http, TimeSpan.FromMinutes(3));
            report.ServerHealthy = healthy;
            if (!healthy)
            {
                report.Error = "llama-server 健康检查超时";
                await WriteReportAsync(evidence, report);
                return 4;
            }

            var samples = new[]
            {
                new TranslationSample("en", "And so, my fellow Americans, ask not what your country can do for you, ask what you can do for your country."),
                new TranslationSample("ja", "今日、東京では晴れで気温は25度です。新しい駅が開業し多くの人が利用しました"),
                new TranslationSample("ko", "오늘 서울은 맑고 기온은 25도입니다. 새로운 지하철역이 개업하여 많은 사람들이 이용했습니다."),
            };

            foreach (var sample in samples)
            {
                string prompt = $"将以下文本翻译为简体中文，注意只需要输出翻译后的结果，不要额外解释：\n\n{sample.Text}";
                var body = new
                {
                    prompt,
                    n_predict = report.Inference.MaxTokens,
                    temperature = report.Inference.Temperature,
                    top_p = report.Inference.TopP,
                    top_k = report.Inference.TopK,
                    repeat_penalty = report.Inference.RepeatPenalty,
                    stop = new[] { "</s>", "<|im_end|>", "<|end|>", "\n\n" },
                };
                string json = JsonSerializer.Serialize(body);
                using var req = new HttpRequestMessage(HttpMethod.Post, "completion")
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                };
                var sw = Stopwatch.StartNew();
                using HttpResponseMessage resp = await http.SendAsync(req);
                string raw = await resp.Content.ReadAsStringAsync();
                sw.Stop();
                string translated = "";
                if (resp.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(raw);
                    translated = doc.RootElement.TryGetProperty("content", out var c) ? c.GetString() ?? "" : "";
                }
                report.Results.Add(new TranslationResult
                {
                    Language = sample.Language,
                    Source = sample.Text,
                    Translation = translated.Trim(),
                    StatusCode = (int)resp.StatusCode,
                    ElapsedMs = sw.ElapsedMilliseconds,
                    RawError = resp.IsSuccessStatusCode ? null : raw,
                });
                Console.WriteLine($"[{sample.Language}] {translated.Trim()} ({sw.ElapsedMilliseconds} ms)");
            }
        }
        catch (Exception ex)
        {
            report.Error = ex.ToString();
            await Console.Error.WriteLineAsync(ex.ToString());
        }
        finally
        {
            report.FinishedUtc = DateTime.UtcNow;
            await WriteReportAsync(evidence, report);
            if (server is { HasExited: false })
            {
                try { server.Kill(entireProcessTree: true); } catch { }
            }
        }
        return string.IsNullOrEmpty(report.Error) ? 0 : 5;
    }

    private static async Task<bool> WaitForHealthAsync(HttpClient http, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var resp = await http.GetAsync("health");
                if (resp.IsSuccessStatusCode) return true;
            }
            catch { }
            await Task.Delay(1000);
        }
        return false;
    }

    private static int ReserveLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "iptv.sln"))) return dir.FullName;
            dir = dir.Parent;
        }
        return Directory.GetCurrentDirectory();
    }

    private static async Task WriteReportAsync(string evidence, ProbeReport report)
    {
        string path = Path.Combine(evidence, "translation_probe.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(report, JsonOpts), Encoding.UTF8);
        Console.WriteLine($"报告已写入：{path}");
    }

    private sealed record TranslationSample(string Language, string Text);

    private sealed class ProbeReport
    {
        public string Model { get; set; } = "";
        public string Server { get; set; } = "";
        public int Port { get; set; }
        public DateTime StartedUtc { get; set; }
        public DateTime FinishedUtc { get; set; }
        public bool ServerHealthy { get; set; }
        public string PromptTemplate { get; set; } = "";
        public InferenceParams Inference { get; set; } = new();
        public List<TranslationResult> Results { get; } = new();
        public string? Error { get; set; }
    }

    private sealed class InferenceParams
    {
        public double Temperature { get; set; }
        public double TopP { get; set; }
        public int TopK { get; set; }
        public double RepeatPenalty { get; set; }
        public int MaxTokens { get; set; }
    }

    private sealed class TranslationResult
    {
        public string Language { get; set; } = "";
        public string Source { get; set; } = "";
        public string Translation { get; set; } = "";
        public int StatusCode { get; set; }
        public long ElapsedMs { get; set; }
        public string? RawError { get; set; }
    }
}
