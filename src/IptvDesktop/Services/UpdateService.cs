using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IptvDesktop.Config;

namespace IptvDesktop.Services;

public sealed record UpdateAssetInfo(
    string Name,
    string DownloadUrl,
    long SizeBytes,
    string? Sha256Hex,
    bool IsPatchPackage);

public sealed record UpdateCheckResult(
    Version CurrentVersion,
    Version? LatestVersion,
    string LatestTag,
    string ReleaseUrl,
    string ReleaseNotes,
    UpdateAssetInfo? PreferredAsset,
    UpdateAssetInfo? FullFallbackAsset,
    bool HasUpdate,
    string? ErrorMessage = null)
{
    public string CurrentVersionText => UpdateService.FormatVersion(CurrentVersion);
    public string LatestVersionText => LatestVersion is null ? LatestTag.TrimStart('v', 'V') : UpdateService.FormatVersion(LatestVersion);
}

/// <summary>
/// 基于 GitHub Releases 的零服务器检查更新与小体积补丁升级服务：
/// 1) 优先调用 GitHub Releases API；若遇限流自动降级为 releases/latest 重定向 + Patch 包 HEAD 探测；
/// 2) 仅下载约 50MB 的 Patch 包（主程序 + 轻量资源），保留现有 Models / vlc / Config / 用户缓存；
/// 3) 下载校验通过后通过独立 PowerShell 脚本等待主进程退出、原位覆盖并重启。
/// </summary>
public static class UpdateService
{
    public const string RepoOwner = "heiheiheibj";
    public const string RepoName = "iptv-desktop";
    public const string LatestApiUrl = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";
    public const string LatestWebUrl = $"https://github.com/{RepoOwner}/{RepoName}/releases/latest";
    public const string ReleasesPageUrl = $"https://github.com/{RepoOwner}/{RepoName}/releases";

    private const long MinValidExeBytes = 1024 * 1024; // 1 MB（单文件 exe 补丁）
    private const long MinValidDllBytes = 100 * 1024;  // 100 KB（多文件版应用 DLL 补丁）

    public static Version GetCurrentVersion()
    {
        var v = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0);
        return NormalizeVersion(v);
    }

    public static string FormatVersion(Version version)
    {
        var norm = NormalizeVersion(version);
        return $"{norm.Major}.{norm.Minor}.{norm.Build}";
    }

    public static Version NormalizeVersion(Version v) =>
        new(Math.Max(0, v.Major), Math.Max(0, v.Minor), Math.Max(0, v.Build));

    public static bool TryParseTagVersion(string? tag, out Version? version)
    {
        version = null;
        if (string.IsNullOrWhiteSpace(tag))
            return false;

        var trimmed = tag.Trim();
        if (trimmed.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[1..];

        var suffixIdx = trimmed.IndexOfAny(new[] { '-', '+' });
        if (suffixIdx >= 0)
            trimmed = trimmed[..suffixIdx];

        if (!Version.TryParse(trimmed, out var parsed))
            return false;

        version = NormalizeVersion(parsed);
        return true;
    }

    public static UpdateCheckResult ParseReleaseJson(string json, Version currentVersion, bool isFullEdition)
    {
        currentVersion = NormalizeVersion(currentVersion);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var tag = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? string.Empty : string.Empty;
        var htmlUrl = root.TryGetProperty("html_url", out var urlEl) ? urlEl.GetString() ?? ReleasesPageUrl : ReleasesPageUrl;
        var body = root.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString() ?? string.Empty : string.Empty;

        if (!TryParseTagVersion(tag, out var latestVersion) || latestVersion is null)
        {
            return new UpdateCheckResult(
                currentVersion,
                null,
                tag,
                htmlUrl,
                body,
                null,
                null,
                false,
                $"无法解析远端版本号：{tag}");
        }

        var assets = new List<UpdateAssetInfo>();
        if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in assetsEl.EnumerateArray())
            {
                var name = item.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? string.Empty : string.Empty;
                var dlUrl = item.TryGetProperty("browser_download_url", out var dlEl) ? dlEl.GetString() ?? string.Empty : string.Empty;
                var size = item.TryGetProperty("size", out var sEl) && sEl.TryGetInt64(out var sVal) ? sVal : 0L;
                string? sha256 = null;
                if (item.TryGetProperty("digest", out var dEl) && dEl.GetString() is { } digestStr &&
                    digestStr.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                {
                    sha256 = digestStr["sha256:".Length..].Trim().ToLowerInvariant();
                }

                if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(dlUrl))
                {
                    bool isPatch = IsPatchAssetName(name);
                    assets.Add(new UpdateAssetInfo(name, dlUrl, size, sha256, isPatch));
                }
            }
        }

        var patchAsset = SelectPreferredPatchAsset(assets);
        var fullAsset = SelectFallbackFullAsset(assets, isFullEdition);
        bool hasUpdate = latestVersion > currentVersion;

        return new UpdateCheckResult(
            currentVersion,
            latestVersion,
            tag,
            htmlUrl,
            body.Trim(),
            patchAsset,
            fullAsset,
            hasUpdate);
    }

    public static bool IsPatchAssetName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;
        var lower = name.Trim().ToLowerInvariant();
        if (lower.EndsWith(".zip", StringComparison.Ordinal))
            return lower.Contains("patch") || lower.Contains("-app-");
        return string.Equals(lower, "iptvdesktop.exe", StringComparison.Ordinal)
            || string.Equals(lower, "iptvdesktop.dll", StringComparison.Ordinal);
    }

    private static UpdateAssetInfo? SelectPreferredPatchAsset(List<UpdateAssetInfo> assets) =>
        assets.FirstOrDefault(a => HasValidSha256(a) &&
                                   a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                                   a.Name.Contains("patch", StringComparison.OrdinalIgnoreCase))
        ?? assets.FirstOrDefault(a => HasValidSha256(a) &&
                                      a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                                      a.Name.Contains("-app-", StringComparison.OrdinalIgnoreCase))
        ?? assets.FirstOrDefault(a => HasValidSha256(a) &&
                                      (string.Equals(a.Name, "IptvDesktop.exe", StringComparison.OrdinalIgnoreCase) ||
                                       string.Equals(a.Name, "IptvDesktop.dll", StringComparison.OrdinalIgnoreCase)));

    private static bool HasValidSha256(UpdateAssetInfo asset) =>
        !string.IsNullOrWhiteSpace(asset.Sha256Hex)
        && asset.Sha256Hex.Length == 64
        && IsHexString(asset.Sha256Hex);

    private static UpdateAssetInfo? SelectFallbackFullAsset(List<UpdateAssetInfo> assets, bool isFullEdition)
    {
        if (isFullEdition)
        {
            return assets.FirstOrDefault(a => a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                                              a.Name.Contains("full", StringComparison.OrdinalIgnoreCase))
                ?? assets.FirstOrDefault(a => a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && !a.IsPatchPackage);
        }

        return assets.FirstOrDefault(a => a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                                          a.Name.Contains("lite", StringComparison.OrdinalIgnoreCase))
            ?? assets.FirstOrDefault(a => a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && !a.IsPatchPackage);
    }

    public static async Task<UpdateCheckResult> CheckForUpdatesAsync(
        HttpClient? httpClient = null,
        Version? currentVersionOverride = null,
        bool? isFullEditionOverride = null,
        CancellationToken cancellationToken = default)
    {
        var currentVersion = NormalizeVersion(currentVersionOverride ?? GetCurrentVersion());
        bool isFullEdition = isFullEditionOverride ?? SubtitleOptions.HasSubtitleAssets();

        using var ownedClient = httpClient is null ? CreateMetadataHttpClient() : null;
        var client = httpClient ?? ownedClient!;

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, LatestApiUrl);
            req.Headers.UserAgent.ParseAdd($"IptvDesktop/{FormatVersion(currentVersion)}");
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

            using var resp = await client.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                return ParseReleaseJson(json, currentVersion, isFullEdition);
            }

            if (resp.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            {
                AppLog.Warn($"[Update] GitHub API 返回 {(int)resp.StatusCode}，降级为网页重定向探测");
                return await CheckViaWebRedirectAsync(client, currentVersion, cancellationToken).ConfigureAwait(false);
            }

            return new UpdateCheckResult(
                currentVersion,
                null,
                string.Empty,
                ReleasesPageUrl,
                string.Empty,
                null,
                null,
                false,
                $"检查更新失败（HTTP {(int)resp.StatusCode}）");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Update] GitHub API 检查异常，尝试降级探测：{ex.Message}");
            try
            {
                return await CheckViaWebRedirectAsync(client, currentVersion, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception fallbackEx)
            {
                return new UpdateCheckResult(
                    currentVersion,
                    null,
                    string.Empty,
                    ReleasesPageUrl,
                    string.Empty,
                    null,
                    null,
                    false,
                    $"无法连接 GitHub：{fallbackEx.Message}");
            }
        }
    }

    private static async Task<UpdateCheckResult> CheckViaWebRedirectAsync(
        HttpClient client,
        Version currentVersion,
        CancellationToken cancellationToken)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, LatestWebUrl);
        req.Headers.UserAgent.ParseAdd($"IptvDesktop/{FormatVersion(currentVersion)}");

        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var finalUri = resp.RequestMessage?.RequestUri?.ToString() ?? string.Empty;
        var tagMarker = "/releases/tag/";
        var idx = finalUri.IndexOf(tagMarker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            return new UpdateCheckResult(
                currentVersion,
                null,
                string.Empty,
                ReleasesPageUrl,
                string.Empty,
                null,
                null,
                false,
                "未能从 GitHub 发布页解析最新版本标签");
        }

        var tag = Uri.UnescapeDataString(finalUri[(idx + tagMarker.Length)..].TrimEnd('/'));
        if (!TryParseTagVersion(tag, out var latestVersion) || latestVersion is null)
        {
            return new UpdateCheckResult(
                currentVersion,
                null,
                tag,
                finalUri,
                string.Empty,
                null,
                null,
                false,
                $"无法解析远端版本号：{tag}");
        }

        bool hasUpdate = latestVersion > currentVersion;
        // 安全边界：网页重定向降级路径无法取得 GitHub API 返回的资产 SHA-256 摘要，
        // 为避免在无完整性校验时静默下载并执行本地提权/替换脚本，降级路径一律禁用自动更新，仅引导用户前往发布页手动下载。
        return new UpdateCheckResult(
            currentVersion,
            latestVersion,
            tag,
            finalUri,
            "已从 GitHub 发布页检测到新版本；由于当前未能获取加密校验摘要（如 API 限流），已禁用自动安装，请点击「打开发布页」手动下载验证。",
            PreferredAsset: null,
            FullFallbackAsset: null,
            hasUpdate);
    }

    public static bool CanWriteInstallDirectory(string? installDir = null)
    {
        var dir = string.IsNullOrWhiteSpace(installDir) ? AppContext.BaseDirectory : installDir;
        try
        {
            var probe = Path.Combine(dir, $"._iptv_update_probe_{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<string> DownloadAndPreparePatchAsync(
        UpdateAssetInfo asset,
        IProgress<(long BytesRead, long? TotalBytes)>? progress = null,
        HttpClient? httpClient = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(asset);
        if (!asset.IsPatchPackage)
            throw new InvalidOperationException("所选更新文件不是增量小包，请前往发布页下载完整包。");
        if (string.IsNullOrWhiteSpace(asset.Sha256Hex) || asset.Sha256Hex.Length != 64 || !IsHexString(asset.Sha256Hex))
            throw new InvalidOperationException("更新包缺少有效的 SHA-256 校验摘要，已拒绝自动安装；请前往发布页手动下载。");
        if (!Uri.TryCreate(asset.DownloadUrl, UriKind.Absolute, out var downloadUri)
            || !string.Equals(downloadUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("更新包下载地址不是有效的 HTTPS 链接，已拒绝自动下载。");

        var rootDir = Path.Combine(Path.GetTempPath(), "IptvDesktopUpdate", Guid.NewGuid().ToString("N"));
        var extractedDir = Path.Combine(rootDir, "extracted");
        Directory.CreateDirectory(rootDir);
        Directory.CreateDirectory(extractedDir);

        var safeFileName = Path.GetFileName(asset.Name);
        if (string.IsNullOrWhiteSpace(safeFileName))
            safeFileName = "patch.zip";
        var downloadPath = Path.Combine(rootDir, safeFileName);
        using var ownedClient = httpClient is null ? CreateDownloadHttpClient() : null;
        var client = httpClient ?? ownedClient!;

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, downloadUri);
            req.Headers.UserAgent.ParseAdd($"IptvDesktop/{FormatVersion(GetCurrentVersion())}");

            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            long? totalBytes = resp.Content.Headers.ContentLength ?? (asset.SizeBytes > 0 ? asset.SizeBytes : null);
            await using (var remoteStream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var fileStream = new FileStream(downloadPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                var buffer = new byte[65536];
                long totalRead = 0;
                int read;
                while ((read = await remoteStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    totalRead += read;
                    progress?.Report((totalRead, totalBytes));
                }
            }

            await using (var checkStream = File.OpenRead(downloadPath))
            {
                var hash = await SHA256.HashDataAsync(checkStream, cancellationToken).ConfigureAwait(false);
                var actualHex = Convert.ToHexString(hash).ToLowerInvariant();
                if (!string.Equals(actualHex, asset.Sha256Hex, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"更新包 SHA-256 校验失败（期望 {asset.Sha256Hex}，实际 {actualHex}）。");
            }

            if (safeFileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                ZipFile.ExtractToDirectory(downloadPath, extractedDir, overwriteFiles: true);
                try { File.Delete(downloadPath); } catch { }
            }
            else if (string.Equals(asset.Name, "IptvDesktop.exe", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(asset.Name, "IptvDesktop.dll", StringComparison.OrdinalIgnoreCase))
            {
                File.Move(downloadPath, Path.Combine(extractedDir, asset.Name), overwrite: true);
            }
            else
            {
                throw new InvalidOperationException($"不支持的增量更新包格式：{asset.Name}");
            }

            // 多文件版补丁：IptvDesktop.dll 存在即有效（运行库 DLL 已在完整版目录，不再重复下发）。
            // 兼容旧版单文件 exe 补丁。
            var newDll = Path.Combine(extractedDir, "IptvDesktop.dll");
            var hasDll = File.Exists(newDll) && new FileInfo(newDll).Length >= MinValidDllBytes;
            var newExe = Path.Combine(extractedDir, "IptvDesktop.exe");
            var hasExe = File.Exists(newExe) && new FileInfo(newExe).Length >= MinValidExeBytes;
            if (!hasDll && !hasExe)
                throw new InvalidDataException("更新包中缺少有效的 IptvDesktop.dll 或 IptvDesktop.exe。");

            return extractedDir;
        }
        catch
        {
            try { Directory.Delete(rootDir, recursive: true); } catch { }
            throw;
        }
    }

    public static string BuildUpdaterScript(string sourceDir, string installDir, int targetPid, string tempRoot)
    {
        static string EscapePs(string s) => s.Replace("'", "''");

        return
            $"$ErrorActionPreference = 'Stop'\r\n" +
            $"$TargetPid = {targetPid}\r\n" +
            $"$SourceDir = '{EscapePs(sourceDir)}'\r\n" +
            $"$InstallDir = '{EscapePs(installDir)}'\r\n" +
            $"$TempRoot = '{EscapePs(tempRoot)}'\r\n" +
            "$BackupRoot = Join-Path $TempRoot 'backup'\r\n" +
            "$backedUp = @()\r\n" +
            "$created = @()\r\n" +
            "$manifest = [ordered]@{ Existing = @(); Added = @() }\r\n" +
            "try {\r\n" +
            $"try {{ Wait-Process -Id $TargetPid -Timeout 20 -ErrorAction SilentlyContinue }} catch {{}}\r\n" +
            $"Start-Sleep -Milliseconds 300\r\n" +
            "New-Item -ItemType Directory -Path $BackupRoot -Force | Out-Null\r\n" +
            $"$files = Get-ChildItem -Path $SourceDir -Recurse -File\r\n" +
            $"foreach ($f in $files) {{\r\n" +
            $"    $rel = $f.FullName.Substring($SourceDir.Length).TrimStart('\\', '/')\r\n" +
            $"    $dst = Join-Path $InstallDir $rel\r\n" +
            $"    $backup = Join-Path $BackupRoot $rel\r\n" +
            $"    $dstDir = Split-Path -Parent $dst\r\n" +
            $"    $backupDir = Split-Path -Parent $backup\r\n" +
            $"    if (-not (Test-Path $dstDir)) {{ New-Item -ItemType Directory -Path $dstDir -Force | Out-Null }}\r\n" +
            $"    if (Test-Path -LiteralPath $dst) {{\r\n" +
            $"        if (-not (Test-Path $backupDir)) {{ New-Item -ItemType Directory -Path $backupDir -Force | Out-Null }}\r\n" +
            $"        Copy-Item -LiteralPath $dst -Destination $backup -Force\r\n" +
            $"        $backedUp += $rel\r\n" +
            $"        $manifest.Existing += [ordered]@{{ RelativePath = $rel; Sha256 = (Get-FileHash -LiteralPath $dst -Algorithm SHA256).Hash }}\r\n" +
            $"    }} else {{\r\n" +
            $"        $created += $rel\r\n" +
            $"        $manifest.Added += $rel\r\n" +
            $"    }}\r\n" +
            $"    for ($i = 0; $i -lt 15; $i++) {{\r\n" +
            $"        try {{\r\n" +
            $"            Copy-Item -LiteralPath $f.FullName -Destination $dst -Force\r\n" +
            $"            break\r\n" +
            $"        }} catch {{\r\n" +
            $"            if ($i -eq 14) {{ throw }}\r\n" +
            $"            Start-Sleep -Milliseconds 300\r\n" +
            $"        }}\r\n" +
            $"    }}\r\n" +
            $"    if ((Get-FileHash -LiteralPath $f.FullName -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath $dst -Algorithm SHA256).Hash) {{ throw \"更新文件校验失败：$rel\" }}\r\n" +
            $"}}\r\n" +
            "$manifest | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $BackupRoot 'manifest.json') -Encoding UTF8\r\n" +
            $"$exe = Join-Path $InstallDir 'IptvDesktop.exe'\r\n" +
            "$dll = Join-Path $InstallDir 'IptvDesktop.dll'\r\n" +
            "if ((-not (Test-Path -LiteralPath $exe)) -and (-not (Test-Path -LiteralPath $dll))) { throw '更新后缺少主程序文件' }\r\n" +
            "$started = Start-Process -FilePath $exe -WorkingDirectory $InstallDir -PassThru\r\n" +
            "Start-Sleep -Seconds 2\r\n" +
            "if ($started.HasExited) { throw '更新后的主程序未能保持运行' }\r\n" +
            "Remove-Item -LiteralPath $BackupRoot -Recurse -Force\r\n" +
            "try { Remove-Item -LiteralPath $TempRoot -Recurse -Force -ErrorAction SilentlyContinue } catch {}\r\n" +
            "exit 0\r\n" +
            "} catch {\r\n" +
            "    $failure = $_\r\n" +
            "    foreach ($rel in $backedUp) {\r\n" +
            "        $backup = Join-Path $BackupRoot $rel\r\n" +
            "        $dst = Join-Path $InstallDir $rel\r\n" +
            "        if (Test-Path -LiteralPath $backup) { Copy-Item -LiteralPath $backup -Destination $dst -Force }\r\n" +
            "    }\r\n" +
            "    foreach ($rel in $created) {\r\n" +
            "        $dst = Join-Path $InstallDir $rel\r\n" +
            "        if (Test-Path -LiteralPath $dst) { Remove-Item -LiteralPath $dst -Force -ErrorAction SilentlyContinue }\r\n" +
            "    }\r\n" +
            "    try { Remove-Item -LiteralPath $TempRoot -Recurse -Force -ErrorAction SilentlyContinue } catch {}\r\n" +
            "    throw $failure\r\n" +
            "}\r\n";
    }

    public static void LaunchUpdater(string extractedDir, string? installDir = null, int? currentPid = null)
    {
        if (string.IsNullOrWhiteSpace(extractedDir) || !Directory.Exists(extractedDir))
            throw new DirectoryNotFoundException($"更新目录不存在：{extractedDir}");

        var targetDir = string.IsNullOrWhiteSpace(installDir)
            ? AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : installDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var tempRoot = Directory.GetParent(extractedDir)?.FullName ?? extractedDir;
        var pid = currentPid ?? Environment.ProcessId;

        var scriptPath = Path.Combine(tempRoot, "apply-update.ps1");
        var scriptContent = BuildUpdaterScript(extractedDir, targetDir, pid, tempRoot);
        File.WriteAllText(scriptPath, scriptContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true
        };
        Process.Start(psi);
    }

    internal static string ResolveReleasePage(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        !string.IsNullOrEmpty(uri.Host) ? uri.AbsoluteUri : ReleasesPageUrl;

    public static void OpenReleasePage(string? url)
    {
        var target = ResolveReleasePage(url);
        Process.Start(new ProcessStartInfo
        {
            FileName = target,
            UseShellExecute = true
        });
    }

    private static bool IsHexString(string text)
    {
        foreach (var ch in text)
        {
            if (!Uri.IsHexDigit(ch))
                return false;
        }
        return text.Length > 0;
    }

    private static HttpClient CreateMetadataHttpClient() => new() { Timeout = TimeSpan.FromSeconds(8) };
    private static HttpClient CreateDownloadHttpClient() => new() { Timeout = TimeSpan.FromMinutes(10) };
}
