using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;

namespace IptvDesktop.Services;

/// <summary>
/// 部分 Windows 版 GnuTLS 无法读取系统根证书。为播放和录像提供同一份受信任根的公开证书，
/// 仍由 VLC 校验服务器的证书链和主机名。
/// </summary>
internal static class VlcTrustStore
{
    private static readonly Lazy<string?> TrustDirectory = new(CreateDirectory);

    internal static void AddOptions(List<string> options)
    {
        if (TrustDirectory.Value is { } path)
            options.Add($"--gnutls-dir-trust={path}");
    }

    private static string? CreateDirectory()
    {
        string? path = null;
        try
        {
            var pem = ExportServerRoots();
            if (pem.Length == 0)
            {
                AppLog.Warn("[VLC] 未找到可用于服务器认证的 Windows 受信任根证书。");
                return null;
            }

            // GnuTLS 3 的目录读取在非 ASCII 路径下可能返回 0 个证书。每次运行独占一个
            // 仅当前用户可写的目录，不能把其它文件或上次启动遗留的根证书也交给 VLC。
            var parent = CacheStore.CacheDirectory;
            if (!Ascii.IsValid(parent))
                parent = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            if (string.IsNullOrEmpty(parent))
                return null;
            var folder = new DirectoryInfo(Path.Combine(parent, $"IptvVlc-{Guid.NewGuid():N}"));
            using var identity = WindowsIdentity.GetCurrent();
            var access = new DirectorySecurity();
            access.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            access.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            folder.Create(access);
            path = folder.FullName;
            File.WriteAllText(Path.Combine(path, "roots.pem"), pem, Encoding.ASCII);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => CleanUp(path);
            return path;
        }
        catch (Exception ex)
        {
            if (path is not null)
                CleanUp(path);
            AppLog.Warn($"[VLC] 准备 Windows 根证书失败，继续使用播放器默认信任库：{ex.GetType().Name}");
            return null;
        }
    }

    internal static string ExportServerRoots()
    {
        using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        using var chain = new X509Chain();
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1")); // TLS Web Server Authentication
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.RevocationMode = X509RevocationMode.Offline;
        var pem = new StringBuilder();
        foreach (var cert in store.Certificates)
        {
            using (cert)
            {
                try
                {
                    if (cert.Extensions.OfType<X509BasicConstraintsExtension>().Any(e => e.CertificateAuthority)
                        && chain.Build(cert) && chain.ChainElements.Count == 1)
                        pem.AppendLine(cert.ExportCertificatePem());
                }
                catch (CryptographicException)
                {
                    // 单张证书损坏或用途不受支持时跳过，不影响其余根证书。
                }
            }
        }
        return pem.ToString();
    }

    private static void CleanUp(string path)
    {
        try
        {
            File.Delete(Path.Combine(path, "roots.pem"));
            Directory.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
