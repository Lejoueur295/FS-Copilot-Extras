namespace FsCopilot.Tests;

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using FsCopilot.Simulation;

public class CpdlcCertificateTests
{
    [Fact]
    public void The_key_cant_be_taken_out()
    {
        using var cert = CpdlcSync.MakeCertificate(X509KeyStorageFlags.UserKeySet);
        Assert.True(cert.HasPrivateKey);
        Assert.True(cert.MatchesHostname("localhost"));
        Assert.ThrowsAny<CryptographicException>(() => cert.Export(X509ContentType.Pfx));
    }

    [Fact]
    public void The_certificate_from_an_older_version_is_kept()
    {
        var file = Path.GetTempFileName();
        try
        {
            using var old = CpdlcSync.MakeCertificate(X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);
            File.WriteAllBytes(file, old.Export(X509ContentType.Pfx));
            using var now = CpdlcSync.FromFile(file, X509KeyStorageFlags.UserKeySet);
            Assert.Equal(old.Thumbprint, now?.Thumbprint);
            File.WriteAllText(file, "broken");
            Assert.Null(CpdlcSync.FromFile(file, X509KeyStorageFlags.UserKeySet));
        }
        finally { File.Delete(file); }
    }
}
