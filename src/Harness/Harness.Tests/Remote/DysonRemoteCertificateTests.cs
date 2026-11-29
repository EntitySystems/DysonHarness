using System.Security.Cryptography;
using DysonHarness;

namespace Harness.Tests;

public class DysonRemoteCertificateTests
{
    internal static (string Dir, DysonPluginVariableProtector Protector) TempStore()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dyson-remote-cert-" + Guid.NewGuid().ToString("N"));
        return (dir, new DysonPluginVariableProtector(Path.Combine(dir, "key", "variable-protection.key")));
    }

    [Fact]
    public void LoadOrCreate_is_stable_across_calls()
    {
        var (dir, protector) = TempStore();
        try
        {
            using var first = DysonRemoteCertificate.LoadOrCreate(dir, protector, "Dyson test").Value;
            using var second = DysonRemoteCertificate.LoadOrCreate(dir, protector, "Dyson test").Value;

            Assert.True(first.HasPrivateKey);
            Assert.Equal(DysonRemoteCertificate.Fingerprint(first), DysonRemoteCertificate.Fingerprint(second));
            Assert.Contains("CN=Dyson test", first.Subject);
            Assert.True(first.NotAfter > DateTime.Now.AddYears(9));

            Assert.True(DysonRemoteCertificate.Delete(dir).IsSuccess);
            using var third = DysonRemoteCertificate.LoadOrCreate(dir, protector, "Dyson test").Value;
            Assert.NotEqual(DysonRemoteCertificate.Fingerprint(first), DysonRemoteCertificate.Fingerprint(third));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Corrupt_pfx_is_regenerated()
    {
        var (dir, protector) = TempStore();
        try
        {
            using var first = DysonRemoteCertificate.LoadOrCreate(dir, protector, "Dyson test").Value;
            File.WriteAllBytes(Path.Combine(dir, DysonRemoteCertificate.PfxFileName), [1, 2, 3]);

            var second = DysonRemoteCertificate.LoadOrCreate(dir, protector, "Dyson test");
            Assert.True(second.IsSuccess, second.IsError ? second.Error : "");
            using var cert = second.Value;
            Assert.True(cert.HasPrivateKey);
            Assert.NotEqual(DysonRemoteCertificate.Fingerprint(first), DysonRemoteCertificate.Fingerprint(cert));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Fingerprint_is_sha256_of_der()
    {
        var (dir, protector) = TempStore();
        try
        {
            using var cert = DysonRemoteCertificate.LoadOrCreate(dir, protector, "Dyson test").Value;
            var fp = DysonRemoteCertificate.Fingerprint(cert);

            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(cert.RawData)), fp);
            Assert.Matches("^[0-9a-f]{64}$", fp);
            Assert.Equal(16, DysonRemoteCertificate.FormatFingerprint(fp).Split(' ').Length);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
