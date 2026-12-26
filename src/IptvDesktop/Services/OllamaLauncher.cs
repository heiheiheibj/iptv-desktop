using System.Diagnostics;
using System.Text.Json;

namespace IptvDesktop.Services;

public sealed record OllamaTagsStatus(bool IsRunning, IReadOnlyList<string> Models);

/// <summary>
/// 本地 Ollama 服务探活、模型校验与自动拉起辅助：开启实时字幕前确保翻译服务与模型可用。
/// </summary>
public static class OllamaLauncher
{
    public const string DownloadUrl = "https://ollama.com/download";
    public const string InstallerDownloadUrl = "https://ollama.com/download/OllamaSetup.exe";
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan StartupWaitTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan InstallWaitTimeout = TimeSpan.FromMinutes(10);

    public static bool IsInstalled => !string.IsNullOrEmpty(FindOllamaExecutable());

    public static bool OpenDownloadPage()
    {
        try
        {
            Process.Start(new ProcessStartInfo(DownloadUrl) { UseShellExecute = true });
            AppLog.Info($"[Translate] 已打开 Ollama 下载页面：{DownloadUrl}");
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Translate] 打开 Ollama 下载页面失败：{ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 下载官方 Windows 安装程序并等待用户完成安装。安装程序按当前用户安装，通常不需要管理员权限。
    /// </summary>
    public static async Task<bool> DownloadAndInstallAsync(
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "IptvDesktop", "OllamaSetup");
        Directory.CreateDirectory(tempRoot);
        var installerPath = Path.Combine(tempRoot, $"OllamaSetup-{Guid.NewGuid():N}.exe");

        try
        {
            progress?.Report("正在下载 Ollama 安装程序…");
            using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            using var response = await client.GetAsync(
                InstallerDownloadUrl,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            await using (var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var output = new FileStream(installerPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[128 * 1024];
                long total = 0;
                var length = response.Content.Headers.ContentLength;
                int read;
                while ((read = await input.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    total += read;
                    if (length is > 0)
                        progress?.Report($"正在下载 Ollama 安装程序… {total * 100 / length.Value}%");
                }
            }

            progress?.Report("正在安装 Ollama，请按安装程序提示完成…");
            using var installer = Process.Start(new ProcessStartInfo(installerPath)
            {
                UseShellExecute = true,
                WorkingDirectory = tempRoot
            });
            if (installer is null)
                return false;

            using var installCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            installCts.CancelAfter(InstallWaitTimeout);
            await installer.WaitForExitAsync(installCts.Token).ConfigureAwait(false);
            if (installer.ExitCode != 0)
            {
                AppLog.Warn($"[Translate] Ollama 安装程序退出码：{installer.ExitCode}");
                return false;
            }

            var deadline = Environment.TickCount64 + 30_000;
            while (Environment.TickCount64 < deadline && !cancellationToken.IsCancellationRequested)
            {
                if (IsInstalled)
                {
                    AppLog.Info("[Translate] Ollama 安装完成");
                    return true;
                }
                await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            }
            return IsInstalled;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Translate] 下载或安装 Ollama 失败：{ex.Message}");
            return false;
        }
        finally
        {
            try
            {
                if (File.Exists(installerPath))
                    File.Delete(installerPath);
            }
            catch
            {
                // 安装程序可能仍由 Windows Shell 持有，清理失败不影响安装结果。
            }
        }
    }

    public static bool LaunchModelPullInTerminal(string modelName)
    {
        if (string.IsNullOrWhiteSpace(modelName))
            return false;

        var sanitized = new string(modelName.Trim().Where(ch =>
            char.IsLetterOrDigit(ch) || ch is ':' or '-' or '_' or '.' or '/').ToArray());
        if (string.IsNullOrWhiteSpace(sanitized))
            return false;

        try
        {
            Process.Start(new ProcessStartInfo("cmd.exe", $"/k ollama pull {sanitized}")
            {
                UseShellExecute = true
            });
            AppLog.Info($"[Translate] 已启动终端拉取模型：ollama pull {sanitized}");
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Translate] 打开终端拉取模型失败：{ex.Message}");
            return false;
        }
    }

    /// <summary>使用已安装的 Ollama 命令行拉取模型，并在完成后返回退出结果。</summary>
    public static async Task<bool> PullModelAsync(
        string modelName,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var sanitized = SanitizeModelName(modelName);
        var exe = FindOllamaCliExecutable();
        if (string.IsNullOrWhiteSpace(sanitized) || string.IsNullOrEmpty(exe))
            return false;

        try
        {
            progress?.Report($"正在下载 Ollama 模型 {sanitized}，首次下载可能需要几分钟…");
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8
            };
            psi.ArgumentList.Add("pull");
            psi.ArgumentList.Add(sanitized);
            using var process = Process.Start(psi);
            if (process is null)
                return false;

            var outputTask = ReadPullOutputAsync(process.StandardOutput, progress, cancellationToken);
            var errorTask = ReadPullOutputAsync(process.StandardError, progress, cancellationToken);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            await Task.WhenAll(outputTask, errorTask).ConfigureAwait(false);
            if (process.ExitCode == 0)
            {
                AppLog.Info($"[Translate] Ollama 模型已下载：{sanitized}");
                return true;
            }

            AppLog.Warn($"[Translate] Ollama 模型下载失败，退出码：{process.ExitCode}");
            return false;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Translate] Ollama 模型下载失败：{ex.Message}");
            return false;
        }
    }

    private static async Task ReadPullOutputAsync(
        StreamReader reader,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
                return;
            if (!string.IsNullOrWhiteSpace(line))
                progress?.Report(line.Trim());
        }
    }

    private static string SanitizeModelName(string modelName) => new(
        (modelName ?? string.Empty).Trim().Where(ch =>
            char.IsLetterOrDigit(ch) || ch is ':' or '-' or '_' or '.' or '/').ToArray());

    public static bool HasConfiguredModel(IReadOnlyList<string> installedModels, string? configuredModel)
    {
        if (installedModels.Count == 0 || string.IsNullOrWhiteSpace(configuredModel))
            return false;

        var target = NormalizeModelName(configuredModel);
        foreach (var candidate in installedModels)
        {
            if (string.Equals(NormalizeModelName(candidate), target, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string NormalizeModelName(string raw)
    {
        var trimmed = raw.Trim();
        return trimmed.Contains(':') ? trimmed : $"{trimmed}:latest";
    }

    public static bool IsLocalOllamaEndpoint(string? rawEndpoint)
    {
        if (string.IsNullOrWhiteSpace(rawEndpoint))
            return false;
        if (!Uri.TryCreate(rawEndpoint.Trim(), UriKind.Absolute, out var uri))
            return false;
        return uri.IsLoopback || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase);
    }

    public static string BuildApiTagsUrl(string rawEndpoint)
    {
        if (!Uri.TryCreate(rawEndpoint.Trim(), UriKind.Absolute, out var uri))
            return string.Empty;
        return $"{uri.Scheme}://{uri.Authority}/api/tags";
    }

    public static string BuildModelsUrl(string rawEndpoint)
    {
        if (!Uri.TryCreate(rawEndpoint.Trim(), UriKind.Absolute, out var uri))
            return string.Empty;
        return $"{uri.Scheme}://{uri.Authority}/v1/models";
    }

    public static async Task<OllamaTagsStatus> GetTagsStatusAsync(
        string? rawEndpoint,
        HttpMessageHandler? handler = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rawEndpoint))
            return new OllamaTagsStatus(false, Array.Empty<string>());

        var tagsUrl = BuildApiTagsUrl(rawEndpoint);
        if (string.IsNullOrEmpty(tagsUrl))
            return new OllamaTagsStatus(false, Array.Empty<string>());

        using var client = handler is null
            ? new HttpClient { Timeout = ProbeTimeout }
            : new HttpClient(handler, disposeHandler: false) { Timeout = ProbeTimeout };

        var models = await FetchTagsAsync(client, tagsUrl, cancellationToken).ConfigureAwait(false);
        if (models is not null)
            return new OllamaTagsStatus(true, models);

        // 兼容同机运行的其它 OpenAI 兼容服务端（如非 11434 端口）
        if (Uri.TryCreate(rawEndpoint.Trim(), UriKind.Absolute, out var uri) && uri.Port != 11434)
        {
            var modelsUrl = BuildModelsUrl(rawEndpoint);
            if (!string.IsNullOrEmpty(modelsUrl) &&
                await ProbeUrlAsync(client, modelsUrl, cancellationToken).ConfigureAwait(false))
            {
                return new OllamaTagsStatus(true, Array.Empty<string>());
            }
        }

        return new OllamaTagsStatus(false, Array.Empty<string>());
    }

    public static async Task<bool> IsRunningAsync(
        string? rawEndpoint,
        HttpMessageHandler? handler = null,
        CancellationToken cancellationToken = default)
    {
        var status = await GetTagsStatusAsync(rawEndpoint, handler, cancellationToken).ConfigureAwait(false);
        return status.IsRunning;
    }

    private static async Task<IReadOnlyList<string>?> FetchTagsAsync(HttpClient client, string url, CancellationToken cancellationToken)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(ProbeTimeout);
            using var response = await client.GetAsync(url, cts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;

            var json = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            var list = new List<string>();
            if (!string.IsNullOrWhiteSpace(json))
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("models", out var modelsArr) &&
                    modelsArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in modelsArr.EnumerateArray())
                    {
                        if (item.TryGetProperty("name", out var nameProp))
                        {
                            var name = nameProp.GetString();
                            if (!string.IsNullOrWhiteSpace(name))
                                list.Add(name.Trim());
                        }
                    }
                }
            }
            return list;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<bool> ProbeUrlAsync(HttpClient client, string url, CancellationToken cancellationToken)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(ProbeTimeout);
            using var response = await client.GetAsync(url, cts.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    public static string? FindOllamaExecutable()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            candidates.Add(Path.Combine(localAppData, "Programs", "Ollama", "ollama app.exe"));
            candidates.Add(Path.Combine(localAppData, "Programs", "Ollama", "ollama.exe"));
            candidates.Add(Path.Combine(localAppData, "Ollama", "ollama app.exe"));
            candidates.Add(Path.Combine(localAppData, "Ollama", "ollama.exe"));
        }
        if (!string.IsNullOrWhiteSpace(programFiles))
        {
            candidates.Add(Path.Combine(programFiles, "Ollama", "ollama app.exe"));
            candidates.Add(Path.Combine(programFiles, "Ollama", "ollama.exe"));
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                candidates.Add(Path.Combine(dir, "ollama app.exe"));
                candidates.Add(Path.Combine(dir, "ollama.exe"));
            }
        }

        return candidates.FirstOrDefault(File.Exists);
    }

    public static string? FindOllamaCliExecutable()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            candidates.Add(Path.Combine(localAppData, "Programs", "Ollama", "ollama.exe"));
            candidates.Add(Path.Combine(localAppData, "Ollama", "ollama.exe"));
        }
        if (!string.IsNullOrWhiteSpace(programFiles))
            candidates.Add(Path.Combine(programFiles, "Ollama", "ollama.exe"));

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                candidates.Add(Path.Combine(dir, "ollama.exe"));
        }
        return candidates.FirstOrDefault(File.Exists);
    }

    public static async Task<bool> TryStartAndWaitAsync(
        string rawEndpoint,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (await IsRunningAsync(rawEndpoint, cancellationToken: cancellationToken).ConfigureAwait(false))
            return true;

        var exe = FindOllamaExecutable();
        if (string.IsNullOrEmpty(exe))
        {
            AppLog.Warn("[Translate] 未在本机找到 Ollama 可执行文件，无法自动启动。");
            return false;
        }

        try
        {
            var isTrayApp = Path.GetFileName(exe).Equals("ollama app.exe", StringComparison.OrdinalIgnoreCase);
            var psi = isTrayApp
                ? new ProcessStartInfo(exe) { UseShellExecute = true }
                : new ProcessStartInfo(exe, "serve") { UseShellExecute = false, CreateNoWindow = true };

            progress?.Report("正在启动本地 Ollama 服务…");
            Process.Start(psi);
            AppLog.Info($"[Translate] 已尝试启动 Ollama：{exe}");
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Translate] 启动 Ollama 失败：{ex.Message}");
            return false;
        }

        var deadline = Environment.TickCount64 + (long)StartupWaitTimeout.TotalMilliseconds;
        while (Environment.TickCount64 < deadline && !cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(400, cancellationToken).ConfigureAwait(false);
            if (await IsRunningAsync(rawEndpoint, cancellationToken: cancellationToken).ConfigureAwait(false))
            {
                AppLog.Info("[Translate] Ollama 服务已就绪");
                return true;
            }
        }

        return false;
    }
}
