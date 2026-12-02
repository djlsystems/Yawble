using System.Security.Cryptography;
using System.Text;

namespace Yawble.Core.Updates;

/// <summary>
/// The publisher's signature on a release's checksum file. A release that is signed carries, beside its checksum file
/// (SHA256SUMS-linux), a file of the same name ending in <see cref="Suffix"/>: the ECDSA P-256 signature over the
/// checksum file's bytes with SHA-256, in the DER form OpenSSL writes, as one line of base64
/// (openssl dgst -sha256 -sign &lt;private key&gt; SHA256SUMS-linux | openssl base64 -A). The app verifies it with the
/// public keys compiled into it (<see cref="PinnedKeys"/>), so a release is the publisher's only when whoever made it
/// holds the private key, which is kept apart from the account that publishes releases.
/// </summary>
public static class ReleaseSignature
{
    /// <summary>The signature file's name is the checksum file's name with this ending.</summary>
    public const string Suffix = ".sig";

    /// <summary>
    /// The publisher's public keys, each the base64 of a SubjectPublicKeyInfo (the body of the PEM file
    /// openssl ec -pubout writes, on one line). A signature by any of them is accepted, so a new key can be added one
    /// release before the old one is removed. With none, the app asks for no signature and trusts the checksum file.
    /// </summary>
    public static readonly IReadOnlyList<string> PinnedKeys =
    [
        // The release key (P-256) for SHA256SUMS-linux and SHA256SUMS-mac, held offline from the account that publishes releases.
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEwdLWJ4t1SlTVny+zzVSr1QnMyah/hVCMho+tzh1ApgVTHHsIeDuKhW0M/MefQPJlGqhLtPsETFbwNOZ+h0wIQg==",
    ];

    /// <summary>Whether <paramref name="signature"/> (base64 text) is a signature of <paramref name="signed"/> by one of <paramref name="keys"/>.</summary>
    public static bool Valid(string signed, string signature, IReadOnlyList<string> keys)
    {
        byte[] der;
        try { der = Convert.FromBase64String(signature.Trim()); }
        catch (FormatException) { return false; }
        var data = Encoding.UTF8.GetBytes(signed);
        foreach (var key in keys)
        {
            try
            {
                using var ecdsa = ECDsa.Create();
                ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(key), out _);
                if (ecdsa.KeySize == 256 && ecdsa.VerifyData(data, der, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)) return true;
            }
            catch (Exception e) when (e is CryptographicException or FormatException)
            {
                // Not a key or not a signature this key can read: the next key is tried, and none accepting it refuses it.
            }
        }
        return false;
    }
}
