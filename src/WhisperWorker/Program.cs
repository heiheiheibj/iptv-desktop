using System.Buffers.Binary;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using IptvDesktop.LiveCaption.Recognition;

namespace WhisperWorker;

/// <summary>
/// whisper.cpp 隔离进程：加载模型一次，通过命名管道提供 RECOGNIZE 服务。
/// 崩溃只会影响本进程，主程序检测到管道断开后自动重启即可。
/// 协议：请求 [4B magic "WRSP"][4B int32 payloadLen][payload]；
///       payload = JSON 头（model/native/threads/language）+ 原始 float32 音频（16kHz mono）。
/// </summary>
internal static class Program
{
    private const int MaxAudioBytes = 16 * 1024 * 1024; // 16MB = 约 4M 采样点 = 4 分钟音频，足够
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private static InProcWhisper? _recognizer;

    private static int Main(string[] args)
    {
        if (args.Length < 4)
        {
            Console.Error.WriteLine("usage: WhisperWorker <pipeName> <modelPath> <nativeDir> <threads> [useGpu]");
            return 2;
        }

        string pipeName = args[0];
        var options = new WhisperOptions
        {
            ModelPath = args[1],
            NativeDirectory = args[2],
            Threads = int.TryParse(args[3], out int t) ? t : 0,
            UseGpu = args.Length > 4 && bool.TryParse(args[4], out bool gpu) && gpu,
        };

        // 关键：先加载模型再监听管道。否则第一次识别请求里包含几十秒的模型加载，
        // 会被主程序的 30 秒响应超时误判为"worker 无响应"→ 杀掉重启 → 无限循环。
        try
        {
            _recognizer = new InProcWhisper(options);
            _recognizer.LoadModel();
        }
        catch
        {
            return 3; // 模型加载失败直接退出，主程序 Connect 会超时并给出明确提示
        }

        using var server = new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.WriteThrough);

        try
        {
            server.WaitForConnection();
            while (server.IsConnected)
            {
                if (!TryReadRequest(server, out var request, out var audio))
                    break;
                var result = Handle(request, audio);
                WriteResponse(server, result);
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"worker error: {ex.Message}");
        }
        finally
        {
            try { server.Disconnect(); } catch { }
        }
        return 0;
    }

    private sealed class Request
    {
        public int Id { get; set; }
        public string Model { get; set; } = "";
        public string Native { get; set; } = "";
        public string? Language { get; set; }
        public int Threads { get; set; }
        public bool UseGpu { get; set; }
    }

    private static bool TryReadRequest(Stream stream, out Request request, out float[] audio)
    {
        request = new Request();
        audio = Array.Empty<float>();
        var header = new byte[8];
        if (!ReadExact(stream, header)) return false;
        int len = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
        if (len <= 0 || len > MaxAudioBytes) return false;
        var payload = new byte[len];
        if (!ReadExact(stream, payload)) return false;

        // 头部：4B int32 JSON 长度 + JSON + 原始 float32 音频
        int jsonLen = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(0, 4));
        if (jsonLen <= 0 || jsonLen >= len) return false;
        string json = Encoding.UTF8.GetString(payload, 4, jsonLen);
        request = JsonSerializer.Deserialize<Request>(json, JsonOptions) ?? new Request();
        int audioLen = len - 4 - jsonLen;
        audio = new float[audioLen / 4];
        Buffer.BlockCopy(payload, 4 + jsonLen, audio, 0, audioLen);
        return true;
    }

    private static bool ReadExact(Stream stream, byte[] buffer)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = stream.Read(buffer, offset, buffer.Length - offset);
            if (read <= 0) return false;
            offset += read;
        }
        return true;
    }

    private static string Handle(Request req, float[] samples)
    {
        try
        {
            var service = _recognizer ?? throw new InvalidOperationException("worker 未初始化模型");
            var result = service.RecognizeCore(samples, req.Language, CancellationToken.None);
            return JsonSerializer.Serialize(new
            {
                ok = true,
                id = req.Id,
                language = result.Language,
                text = result.Text,
                elapsed = result.ElapsedMilliseconds,
            });
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, id = req.Id, error = ex.ToString() });
        }
    }

    private static void WriteResponse(Stream stream, string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        var len = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(len, bytes.Length);
        stream.Write(len);
        stream.Write(bytes);
        stream.Flush();
    }
}
