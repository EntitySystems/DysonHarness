using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace DysonHarness;

/// <summary>
/// Self-signed ECDSA P-256 server certificate for the Remote Device Access LAN server. Stored as PKCS#12 at
/// <c>{dir}/remote-cert.pfx</c>; its random password sits next to it (<c>remote-cert.pwd</c>), sealed with the
/// existing <see cref="DysonPluginVariableProtector"/> key. Clients pin <see cref="Fingerprint"/>.
/// </summary>
public static class DysonRemoteCertificate
{
    public const string PfxFileName = "remote-cert.pfx";
    public const string PasswordFileName = "remote-cert.pwd";

    // Protector scope for the password envelope (the protector requires a non-shared subject + installation id).
    private static readonly Guid ProtectorScopeId = new("a7c1f1d2-5b8e-4c55-9d1f-2f1e0d7a3b10");
    private const string ProtectorVariable = "remote-cert-password";

    /// <summary><c>{root}/remote</c> for the app mode.</summary>
    public static string GetDirectory(DysonAppMode mode) => Path.Combine(DysonAppPaths.GetRoot(mode), "remote");

    /// <summary>Lowercase hex SHA-256 of the certificate DER (64 chars).</summary>
    public static string Fingerprint(X509Certificate2 certificate) =>
        Convert.ToHexStringLower(SHA256.HashData(certificate.RawData));

    /// <summary>Fingerprint as space-separated groups of 4 for manual comparison.</summary>
    public static string FormatFingerprint(string hex)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < hex.Length; i += 4)
        {
            if (i > 0) sb.Append(' ');
            sb.Append(hex.AsSpan(i, Math.Min(4, hex.Length - i)));
        }

        return sb.ToString();
    }

    public static Result<X509Certificate2, string> LoadOrCreate(
        string directory,
        DysonPluginVariableProtector protector,
        string commonName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentNullException.ThrowIfNull(protector);
        var pfxPath = Path.Combine(directory, PfxFileName);
        var pwdPath = Path.Combine(directory, PasswordFileName);
        try
        {
            Directory.CreateDirectory(directory);
            if (File.Exists(pfxPath) && File.Exists(pwdPath))
            {
                var password = ReadPassword(pwdPath, protector);
                if (password.IsSuccess)
                {
                    try
                    {
                        return Result<X509Certificate2, string>.AsValue(Load(pfxPath, password.Value));
                    }
                    catch (CryptographicException)
                    {
                        // Corrupt PFX or a half-written pfx/pwd pair: regenerate below.
                    }
                }
                // Unreadable password or PFX: fall through and regenerate (clients will see a new fingerprint).
            }

            return Create(pfxPath, pwdPath, protector, commonName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            return Result<X509Certificate2, string>.AsError($"Remote access certificate failed: {ex.Message}", ex);
        }
    }

    /// <summary>Deletes the stored certificate so the next <see cref="LoadOrCreate"/> makes a new one.</summary>
    public static VoidResult<string> Delete(string directory)
    {
        try
        {
            File.Delete(Path.Combine(directory, PfxFileName));
            File.Delete(Path.Combine(directory, PasswordFileName));
            return VoidResult<string>.Success;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return VoidResult<string>.AsError($"Could not delete the certificate: {ex.Message}", ex);
        }
    }

    private static Result<X509Certificate2, string> Create(
        string pfxPath,
        string pwdPath,
        DysonPluginVariableProtector protector,
        string commonName)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var name = new X500DistinguishedName("CN=" + commonName.Replace(",", " ", StringComparison.Ordinal));
        var request = new CertificateRequest(name, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid("1.3.6.1.5.5.7.3.1")], false));
        var now = DateTimeOffset.UtcNow;
        using var created = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(10));

        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var envelope = protector.Protect(DysonSubjects.Local, ProtectorScopeId, ProtectorVariable, password);
        if (envelope.IsError)
            return Result<X509Certificate2, string>.AsError(envelope.Error);

        var pfx = created.Export(X509ContentType.Pkcs12, password);
        WriteOwnerOnly(pwdPath, envelope.Value);
        WriteOwnerOnly(pfxPath, pfx);
        return Result<X509Certificate2, string>.AsValue(Load(pfxPath, password));
    }

    private static Result<string, string> ReadPassword(string pwdPath, DysonPluginVariableProtector protector)
    {
        var secret = protector.Unprotect(DysonSubjects.Local, ProtectorScopeId, ProtectorVariable, File.ReadAllBytes(pwdPath));
        if (secret.IsError)
            return Result<string, string>.AsError(secret.Error);
        using var value = secret.Value;
        return Result<string, string>.AsValue(value.RevealForRuntime());
    }

    // Loaded from the PFX (not the in-memory CreateSelfSigned cert) so SChannel gets a usable private key on Windows.
    private static X509Certificate2 Load(string pfxPath, string password) =>
        X509CertificateLoader.LoadPkcs12FromFile(pfxPath, password, X509KeyStorageFlags.Exportable);

    private static void WriteOwnerOnly(string path, byte[] bytes)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllBytes(temp, bytes);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(temp, path, overwrite: true);
    }
}
