using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;

namespace AutoOrg.Runtime;

public enum ProxyTlsInterceptMode
{
    Off,
    Credentials,
    All
}

/// <summary>
/// Host-side Certificate Authority for <see cref="SandboxEgressProxy"/>.
/// Holds the CA private key strictly on the host (ephemeral in-memory or loaded from host-only PEM files),
/// exports only the public CA certificate PEM to sandboxes, and mints/caches short-lived leaf server certs
/// for proxy-hop TLS and TLS-terminating HTTPS <c>CONNECT</c> interception.
/// </summary>
public sealed partial class ProxyCertificateAuthority : IDisposable
{
    private const int MaxCachedLeafCerts = 512;
    private static readonly TimeSpan RetiredCertGracePeriod = TimeSpan.FromSeconds(60);

    private readonly X509Certificate2 _caCert;
    private readonly byte[] _caSkiBytes;
    private readonly ConcurrentDictionary<string, X509Certificate2> _leafCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(DateTime RetiredAtUtc, X509Certificate2 Cert)> _retiredCerts = [];
    private readonly object _mintLock = new();
    private bool _disposed;

    public string CaCertificatePem { get; }
    public string CaThumbprint => _caCert.Thumbprint;

    [GeneratedRegex(@"^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)*$", RegexOptions.Compiled)]
    private static partial Regex DnsHostRegex();

    public static bool IsValidTlsHost(string? host)
    {
        var normalized = NormalizeHost(host);
        if (string.IsNullOrEmpty(normalized) || normalized.Length > 253)
            return false;
        if (IPAddress.TryParse(normalized, out _))
            return true;
        return DnsHostRegex().IsMatch(normalized);
    }

    private ProxyCertificateAuthority(X509Certificate2 caCert, byte[] caSkiBytes)
    {
        _caCert = caCert;
        _caSkiBytes = caSkiBytes;
        CaCertificatePem = caCert.ExportCertificatePem().TrimEnd() + "\n";
    }

    public static ProxyTlsInterceptMode ParseInterceptMode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return ProxyTlsInterceptMode.Off;
        return raw.Trim().ToLowerInvariant() switch
        {
            "off" or "false" or "none" or "0" => ProxyTlsInterceptMode.Off,
            "credentials" or "creds" or "true" or "1" => ProxyTlsInterceptMode.Credentials,
            "all" => ProxyTlsInterceptMode.All,
            _ => throw new SandboxException(SandboxErrorCode.ProviderError,
                $"Invalid [sandboxes].proxy_tls_intercept '{raw}': expected 'off', 'credentials', or 'all'.")
        };
    }

    public static ProxyCertificateAuthority CreateEphemeral(string commonName = "AutoOrg Sandbox Egress CA")
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest($"CN={commonName}", ecdsa, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(
            certificateAuthority: true,
            hasPathLengthConstraint: true,
            pathLengthConstraint: 0,
            critical: true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign,
            critical: true));
        var ski = new X509SubjectKeyIdentifierExtension(req.PublicKey, critical: false);
        req.CertificateExtensions.Add(ski);
        req.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromSubjectKeyIdentifier(ski));

        var now = DateTimeOffset.UtcNow;
        var cert = req.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(30));
        var skiBytes = ExtractSkiBytes(cert);
        return new ProxyCertificateAuthority(EnsureSChannelCompatible(cert), skiBytes);
    }

    public static ProxyCertificateAuthority LoadFromPemFiles(string certPath, string keyPath)
    {
        if (!File.Exists(certPath))
            throw new SandboxException(SandboxErrorCode.ProviderError, $"Configured [sandboxes].proxy_ca_cert '{certPath}' does not exist.");
        if (!File.Exists(keyPath))
            throw new SandboxException(SandboxErrorCode.ProviderError, $"Configured [sandboxes].proxy_ca_key '{keyPath}' does not exist.");

        try
        {
            var certPem = File.ReadAllText(certPath, Encoding.UTF8);
            var keyPem = File.ReadAllText(keyPath, Encoding.UTF8);
            var loaded = X509Certificate2.CreateFromPem(certPem, keyPem);
            if (!loaded.HasPrivateKey)
            {
                loaded.Dispose();
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    $"Configured [sandboxes].proxy_ca_cert / proxy_ca_key did not produce a certificate with a private key.");
            }
            var bc = loaded.Extensions.OfType<X509BasicConstraintsExtension>().FirstOrDefault();
            if (bc is null || !bc.CertificateAuthority)
            {
                loaded.Dispose();
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    $"Configured [sandboxes].proxy_ca_cert '{certPath}' is not a CA certificate (BasicConstraints CA=true is required).");
            }
            if (loaded.NotAfter.ToUniversalTime() <= DateTime.UtcNow)
            {
                loaded.Dispose();
                throw new SandboxException(SandboxErrorCode.ProviderError,
                    $"Configured [sandboxes].proxy_ca_cert '{certPath}' has expired (NotAfter={loaded.NotAfter.ToUniversalTime():O}).");
            }
            var skiBytes = ExtractSkiBytes(loaded);
            return new ProxyCertificateAuthority(EnsureSChannelCompatible(loaded), skiBytes);
        }
        catch (SandboxException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new SandboxException(SandboxErrorCode.ProviderError,
                $"Failed to load [sandboxes].proxy_ca_cert/proxy_ca_key: {ex.Message}", ex);
        }
    }

    public X509Certificate2 GetOrCreateServerCertificate(string host, IEnumerable<string>? extraSans = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var normalizedHost = NormalizeHost(host);
        if (!IsValidTlsHost(normalizedHost))
            throw new SandboxException(SandboxErrorCode.ProviderError, $"Cannot mint TLS server certificate for invalid host '{host}'.");

        var sanList = new SortedSet<string>(StringComparer.OrdinalIgnoreCase) { normalizedHost };
        if (extraSans is not null)
        {
            foreach (var raw in extraSans)
            {
                var clean = NormalizeHost(raw);
                if (IsValidTlsHost(clean))
                    sanList.Add(clean);
            }
        }

        var cacheKey = string.Join("|", sanList);
        if (_leafCache.TryGetValue(cacheKey, out var cached) && cached.NotAfter.ToUniversalTime() > DateTime.UtcNow.AddMinutes(5))
            return cached;

        lock (_mintLock)
        {
            if (_leafCache.TryGetValue(cacheKey, out cached) && cached.NotAfter.ToUniversalTime() > DateTime.UtcNow.AddMinutes(5))
                return cached;

            SweepRetiredLocked();

            if (_leafCache.TryRemove(cacheKey, out var expiredOld))
                _retiredCerts.Add((DateTime.UtcNow, expiredOld));

            if (_leafCache.Count >= MaxCachedLeafCerts)
            {
                foreach (var kv in _leafCache)
                {
                    if (_leafCache.TryRemove(kv.Key, out var old))
                    {
                        _retiredCerts.Add((DateTime.UtcNow, old));
                        break;
                    }
                }
            }

            var minted = MintLeafCertificate(normalizedHost, sanList);
            _leafCache[cacheKey] = minted;
            return minted;
        }
    }

    private void SweepRetiredLocked()
    {
        var cutoff = DateTime.UtcNow - RetiredCertGracePeriod;
        for (int i = _retiredCerts.Count - 1; i >= 0; i--)
        {
            if (_retiredCerts[i].RetiredAtUtc <= cutoff)
            {
                try { _retiredCerts[i].Cert.Dispose(); } catch { }
                _retiredCerts.RemoveAt(i);
            }
        }
    }

    private X509Certificate2 MintLeafCertificate(string primaryHost, IEnumerable<string> sans)
    {
        using var leafKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var cn = primaryHost.Length > 64 ? primaryHost[..64] : primaryHost;
        var req = new CertificateRequest($"CN={cn}", leafKey, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, critical: true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
            critical: true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") },
            critical: false));

        var ski = new X509SubjectKeyIdentifierExtension(req.PublicKey, critical: false);
        req.CertificateExtensions.Add(ski);
        if (_caSkiBytes.Length > 0)
            req.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromSubjectKeyIdentifier(_caSkiBytes));

        var sanBuilder = new SubjectAlternativeNameBuilder();
        foreach (var entry in sans)
        {
            if (IPAddress.TryParse(entry, out var ip))
                sanBuilder.AddIpAddress(ip);
            else
                sanBuilder.AddDnsName(entry);
        }
        req.CertificateExtensions.Add(sanBuilder.Build());

        Span<byte> serial = stackalloc byte[16];
        RandomNumberGenerator.Fill(serial);
        serial[0] &= 0x7F; // positive ASN.1 INTEGER
        if (serial[0] == 0) serial[0] = 1;

        var now = DateTimeOffset.UtcNow;
        var notBefore = now.AddMinutes(-5);
        var caNotBefore = new DateTimeOffset(_caCert.NotBefore.ToUniversalTime(), TimeSpan.Zero);
        if (notBefore < caNotBefore) notBefore = caNotBefore;
        var notAfter = now.AddDays(7);
        var caNotAfter = new DateTimeOffset(_caCert.NotAfter.ToUniversalTime(), TimeSpan.Zero);
        if (notAfter > caNotAfter) notAfter = caNotAfter;
        if (notAfter <= notBefore)
            throw new SandboxException(SandboxErrorCode.ProviderError,
                $"Proxy CA certificate has expired or expires too soon (NotAfter={caNotAfter:O}); cannot mint leaf certificate.");

        X509Certificate2 pubCert;
        using (var caEcdsa = _caCert.GetECDsaPrivateKey())
        {
            if (caEcdsa is not null)
            {
                pubCert = req.Create(_caCert.SubjectName, X509SignatureGenerator.CreateForECDsa(caEcdsa), notBefore, notAfter, serial);
            }
            else
            {
                using var caRsa = _caCert.GetRSAPrivateKey()
                    ?? throw new SandboxException(SandboxErrorCode.ProviderError,
                        "Proxy CA certificate must use an ECDSA or RSA private key.");
                pubCert = req.Create(_caCert.SubjectName, X509SignatureGenerator.CreateForRSA(caRsa, RSASignaturePadding.Pkcs1), notBefore, notAfter, serial);
            }
        }
        using (pubCert)
        {
            var withKey = pubCert.CopyWithPrivateKey(leafKey);
            return EnsureSChannelCompatible(withKey);
        }
    }

    private static X509Certificate2 EnsureSChannelCompatible(X509Certificate2 cert)
    {
        if (!OperatingSystem.IsWindows()) return cert;
        var pfx = cert.Export(X509ContentType.Pfx);
        cert.Dispose();
        return X509CertificateLoader.LoadPkcs12(pfx, password: null, X509KeyStorageFlags.EphemeralKeySet);
    }

    private static byte[] ExtractSkiBytes(X509Certificate2 cert)
    {
        var ski = cert.Extensions.OfType<X509SubjectKeyIdentifierExtension>().FirstOrDefault();
        if (ski?.SubjectKeyIdentifierBytes is { Length: > 0 } bytes)
            return bytes.ToArray();
        return SHA1.HashData(cert.PublicKey.EncodedKeyValue.RawData);
    }

    public static string NormalizeHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return "";
        return host.Trim().Trim('[', ']').TrimEnd('.').ToLowerInvariant();
    }

    /// <summary>
    /// Writes the public CA PEM and a combined system+proxy CA bundle on the host for <c>local_dir</c> sandboxes.
    /// Never writes any private key.
    /// </summary>
    public static (string TempDir, string CaCertPath, string CaBundlePath, string CurlHomePath) WriteHostCaBundleFiles(string caPem)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"aorg-proxy-ca-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var caPath = Path.Combine(dir, "proxy-ca.pem");
        var bundlePath = Path.Combine(dir, "proxy-ca-bundle.pem");
        var normalizedCa = caPem.TrimEnd() + "\n";
        File.WriteAllText(caPath, normalizedCa, Encoding.UTF8);

        string? systemBundle = new[]
        {
            "/etc/ssl/certs/ca-certificates.crt",
            "/etc/pki/tls/certs/ca-bundle.crt",
            "/etc/ssl/cert.pem",
            "/etc/ssl/certs/ca-bundle.crt"
        }.FirstOrDefault(File.Exists);

        if (systemBundle is not null)
        {
            var sysText = File.ReadAllText(systemBundle, Encoding.UTF8).TrimEnd();
            File.WriteAllText(bundlePath, sysText + "\n" + normalizedCa, Encoding.UTF8);
        }
        else
        {
            File.WriteAllText(bundlePath, normalizedCa, Encoding.UTF8);
        }
        File.WriteAllText(Path.Combine(dir, ".curlrc"), $"proxy-cacert = {bundlePath}\n", Encoding.UTF8);
        return (dir, caPath, bundlePath, dir);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_mintLock)
        {
            foreach (var kv in _leafCache)
            {
                if (_leafCache.TryRemove(kv.Key, out var cert))
                    try { cert.Dispose(); } catch { }
            }
            foreach (var (_, cert) in _retiredCerts)
                try { cert.Dispose(); } catch { }
            _retiredCerts.Clear();
        }
        try { _caCert.Dispose(); } catch { }
    }
}
