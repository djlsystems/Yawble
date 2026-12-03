using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Yawble.Core.Credentials;

namespace Yawble.Core.Gateway;

/// <summary>
/// This computer's "Read the web" certificate authority: what a run's gateway signs a site's stand-in certificate with
/// when it reads an https site for a team with Read the web on (<see cref="RunGateway"/>, ReadWebTunnel).
/// <para>
/// Made on first use: an ECDSA P-256 key and a self-signed CA certificate (path length 0: it signs site certificates
/// only), both kept in the app's credential store (<see cref="KeyName"/>, <see cref="CertName"/>: Windows Credential
/// Manager, the macOS Keychain, the Linux Secret Service, or the owner-only file fallback), like the app's other
/// secrets. P-256 keeps the key small enough for every store. The private key is held by the core only: it never
/// enters a run (no file, variable or argument); a run gets the public certificate alone (<see cref="CertificatePem"/>).
/// </para>
/// <para>Site certificates are made in memory per host, valid for <see cref="LeafLifetime"/>, and cached until a day before they end.</para>
/// </summary>
public sealed class ReadWebCa(ICredentialStore store, TimeProvider? clock = null)
{
    public const string KeyName = "read-web-ca.key";
    public const string CertName = "read-web-ca.cert";
    public const string Subject = "CN=Yawble Read the web CA (this computer only), O=Yawble";

    public static readonly TimeSpan LeafLifetime = TimeSpan.FromDays(7);
    public const int MaxCachedLeaves = 2000;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private X509Certificate2? _ca;
    private readonly ConcurrentDictionary<string, X509Certificate2> _leaves = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The CA certificate with its private key (made and stored on first use). Throws what the store throws.</summary>
    private X509Certificate2 Ca()
    {
        lock (_gate)
        {
            if (_ca is not null) return _ca;
            if (Load() is { } found) return _ca = found;
            var made = Make();
            store.Set(KeyName, Convert.ToBase64String(made.Key));
            store.Set(CertName, Convert.ToBase64String(made.Cert.RawData));
            return _ca = made.Cert;
        }
    }

    private X509Certificate2? Load()
    {
        if (store.Get(KeyName) is not { } keyText || store.Get(CertName) is not { } certText) return null;
        try
        {
            var ecdsa = ECDsa.Create();
            ecdsa.ImportPkcs8PrivateKey(Convert.FromBase64String(keyText), out _);
            using var pub = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(certText));
            if (pub.NotAfter.ToUniversalTime() < _clock.GetUtcNow().UtcDateTime.AddDays(30)) return null; // near its end: a new one
            return pub.CopyWithPrivateKey(ecdsa); // throws when the key is not the certificate's
        }
        catch (Exception e) when (e is FormatException or CryptographicException or ArgumentException)
        {
            return null; // damaged: a new CA replaces it
        }
    }

    private (X509Certificate2 Cert, byte[] Key) Make()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(Subject, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        var now = _clock.GetUtcNow();
        var cert = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(10));
        return (cert, key.ExportPkcs8PrivateKey());
    }

    /// <summary>The CA's public certificate as PEM: the one thing of it a run gets.</summary>
    public string CertificatePem() => Pem(Ca());

    /// <summary>The CA's public certificate (no private key).</summary>
    public X509Certificate2 PublicCertificate() => X509CertificateLoader.LoadCertificate(Ca().RawData);

    /// <summary>
    /// A CA bundle for the clients that replace the system's roots with a file (OpenSSL's SSL_CERT_FILE, Python's
    /// REQUESTS_CA_BUNDLE, git's http.sslCAInfo, curl's CURL_CA_BUNDLE): <paramref name="systemRoots"/> and this CA.
    /// </summary>
    public string BundlePem(IEnumerable<X509Certificate2> systemRoots)
    {
        var sb = new StringBuilder();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var root in systemRoots)
            if (seen.Add(root.Thumbprint)) sb.Append(Pem(root));
        sb.Append(CertificatePem());
        return sb.ToString();
    }

    /// <summary>The system's trusted roots as this process sees them (current user and machine).</summary>
    public static IEnumerable<X509Certificate2> SystemRoots()
    {
        foreach (var location in new[] { StoreLocation.CurrentUser, StoreLocation.LocalMachine })
        {
            X509Certificate2Collection found;
            try
            {
                using var roots = new X509Store(StoreName.Root, location);
                roots.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
                found = roots.Certificates;
            }
            catch (CryptographicException)
            {
                continue;
            }
            foreach (var c in found) yield return c;
        }
    }

    public static string Pem(X509Certificate2 cert) => new string(PemEncoding.Write("CERTIFICATE", cert.RawData)) + "\n";

    /// <summary>A certificate for <paramref name="host"/> signed by this CA, with its private key (made once, cached).</summary>
    public X509Certificate2 LeafFor(string host)
    {
        var now = _clock.GetUtcNow();
        if (_leaves.TryGetValue(host, out var cached) && cached.NotAfter.ToUniversalTime() > now.UtcDateTime.AddDays(1)) return cached;
        var leaf = MakeLeaf(host, now);
        if (_leaves.Count >= MaxCachedLeaves) _leaves.Clear();
        _leaves[host] = leaf;
        return leaf;
    }

    private X509Certificate2 MakeLeaf(string host, DateTimeOffset now)
    {
        var ca = Ca();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(new X500DistinguishedName("CN=" + host.Replace(",", "").Replace("=", "").Replace("+", "")), key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        if (System.Net.IPAddress.TryParse(host, out var ip)) san.AddIpAddress(ip);
        else san.AddDnsName(host);
        request.CertificateExtensions.Add(san.Build(true));
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(ca, true, false));
        var notAfter = now + LeafLifetime;
        if (notAfter > ca.NotAfter.ToUniversalTime()) notAfter = ca.NotAfter.ToUniversalTime();
        using var signed = request.Create(ca, now.AddHours(-1), notAfter, RandomNumberGenerator.GetBytes(16));
        using var withKey = signed.CopyWithPrivateKey(key);
        // Through PKCS#12 once: Windows' TLS (schannel) cannot serve a certificate whose key exists only in memory.
        return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null);
    }
}
