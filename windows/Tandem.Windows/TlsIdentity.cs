using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Tandem;

/// <summary>
/// Własny certyfikat komputera do szyfrowanego połączenia z iPhone'em (HTTPS/WSS w sieci lokalnej).
/// Tworzony raz przy pierwszym uruchomieniu (ECDSA P-256, ważny 30 lat) i trzymany w %APPDATA%\Tandem\tls.pfx,
/// zaszyfrowany kluczem konta Windows (DPAPI). Odcisk SHA-256 jedzie w kodzie QR – iPhone ufa tylko certyfikatowi
/// o dokładnie tym odcisku, więc nikt w sieci nie podszyje się pod PC ani nie podsłucha tokenu i danych.
/// </summary>
public static class TlsIdentity
{
    private static string FilePath => Path.Combine(Config.Folder, "tls.pfx");
    private static readonly byte[] Entropy = "Tandem TLS identity v1"u8.ToArray();
    private static X509Certificate2? _cert;

    public static X509Certificate2 Certificate => _cert ??= LoadOrCreate();

    /// <summary>SHA-256 całego certyfikatu (DER), base64url bez „=” – ten sam zapis liczy iPhone.</summary>
    public static string Fingerprint => FingerprintOf(Certificate);

    public static string FingerprintOf(X509Certificate cert) =>
        Convert.ToBase64String(SHA256.HashData(cert.GetRawCertData()))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static X509Certificate2 LoadOrCreate()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var pfx = ProtectedData.Unprotect(File.ReadAllBytes(FilePath), Entropy, DataProtectionScope.CurrentUser);
                var loaded = Import(pfx);
                if (loaded.NotAfter > DateTime.Now.AddDays(30)) return loaded;
            }
        }
        catch
        {
            // Uszkodzony albo z innego konta – robimy nowy (iPhone trzeba będzie sparować ponownie).
        }

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN=Tandem {Environment.MachineName}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid("1.3.6.1.5.5.7.3.1")], false)); // uwierzytelnianie serwera
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("tandem.local");
        request.CertificateExtensions.Add(san.Build());

        using var created = request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(30));
        var bytes = created.Export(X509ContentType.Pfx);
        Directory.CreateDirectory(Config.Folder);
        File.WriteAllBytes(FilePath, ProtectedData.Protect(bytes, Entropy, DataProtectionScope.CurrentUser));
        return Import(bytes);
    }

    // Klucz z PFX musi być zapisany (nie „ulotny”) – inaczej SChannel w Windowsie nie przyjmie go do TLS.
    private static X509Certificate2 Import(byte[] pfx) =>
        X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.UserKeySet);
}
