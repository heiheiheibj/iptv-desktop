using System.Diagnostics;

namespace IptvDesktop.Services;

/// <summary>用 FFmpeg concat 分离器拼接多段 TS：不重编码，按用户设置输出 .mp4 或 .ts。</summary>
public static class FfmpegConcatRemuxer
{
    public static bool IsAvailable => !string.IsNullOrEmpty(RecordingService.FindFfmpegExecutable());

    public static string? Concat(IReadOnlyList<string> segmentPaths, string targetPath, bool toMp4)
    {
        ArgumentNullException.ThrowIfNull(segmentPaths);
        if (segmentPaths.Count == 0)
            return null;

        var ffmpeg = RecordingService.FindFfmpegExecutable();
        if (string.IsNullOrEmpty(ffmpeg))
            return null;

        var listPath = Path.Combine(Path.GetDirectoryName(segmentPaths[0])!, "list.txt");
        try
        {
            var sb = new System.Text.StringBuilder();
            foreach (var segment in segmentPaths)
            {
                if (!File.Exists(segment))
                    throw new FileNotFoundException("录像分段缺失", segment);
                sb.Append("file '").Append(Path.GetFullPath(segment).Replace('\\', '/').Replace("'", "\\'")).Append("'\n");
            }
            File.WriteAllText(listPath, sb.ToString(), new System.Text.UTF8Encoding(false));

            var psi = new ProcessStartInfo(ffmpeg)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            psi.ArgumentList.Add("-y");
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add("concat");
            psi.ArgumentList.Add("-safe");
            psi.ArgumentList.Add("0");
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(listPath);
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("copy");
            if (toMp4)
            {
                psi.ArgumentList.Add("-movflags");
                psi.ArgumentList.Add("+faststart");
            }
            else
            {
                psi.ArgumentList.Add("-f");
                psi.ArgumentList.Add("mpegts");
            }
            psi.ArgumentList.Add(targetPath);

            using var proc = Process.Start(psi);
            if (proc is null)
                return null;
            // FFmpeg 会向 stderr 打印大量警告，不排空会填满 4KB 管道导致死锁
            proc.BeginErrorReadLine();
            proc.BeginOutputReadLine();
            if (!proc.WaitForExit(300_000))
            {
                try { proc.Kill(); } catch { }
                return null;
            }
            if (proc.ExitCode != 0 || !File.Exists(targetPath) || new FileInfo(targetPath).Length == 0)
            {
                AppLog.Warn($"[Record] FFmpeg concat 失败（exit={proc.ExitCode}），回退字节拼接");
                try { if (File.Exists(targetPath)) File.Delete(targetPath); } catch { }
                return null;
            }
            AppLog.Info($"[Record] FFmpeg concat 完成 -> {targetPath}");
            return targetPath;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Record] FFmpeg concat 异常，回退字节拼接：{ex.Message}");
            try { if (File.Exists(targetPath)) File.Delete(targetPath); } catch { }
            return null;
        }
        finally
        {
            try { if (File.Exists(listPath)) File.Delete(listPath); } catch { }
        }
    }
}
