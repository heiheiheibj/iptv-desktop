using System.Security.Cryptography.X509Certificates;
using IptvDesktop.Services;

namespace IptvDesktop.Tests;

public class VlcTrustStoreTests
{
    [Fact]
    public void AddOptions_ReusesAnIsolatedDirectoryWithOnlyPublicWindowsRootCertificates()
    {
        var playback = new List<string>();
        var recording = new List<string>();
        VlcTrustStore.AddOptions(playback);
        VlcTrustStore.AddOptions(recording);
        var option = Assert.Single(playback);
        Assert.Equal(option, Assert.Single(recording));
        const string prefix = "--gnutls-dir-trust=";
        Assert.StartsWith(prefix, option);
        var file = Assert.Single(Directory.GetFiles(option[prefix.Length..]));
        var pem = File.ReadAllText(file);
        Assert.DoesNotContain("PRIVATE KEY", pem);
        using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        var trusted = new HashSet<string>();
        foreach (var root in store.Certificates)
        {
            using (root)
                trusted.Add(root.Thumbprint);
        }
        var certs = new X509Certificate2Collection();
        certs.ImportFromPem(pem);
        Assert.NotEmpty(certs);
        foreach (var cert in certs)
        {
            using (cert)
            {
                Assert.Contains(cert.Thumbprint, trusted);
                Assert.Contains(cert.Extensions.OfType<X509BasicConstraintsExtension>(), e => e.CertificateAuthority);
            }
        }
    }
}
