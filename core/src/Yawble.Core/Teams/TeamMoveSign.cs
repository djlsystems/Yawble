using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Yawble.Core.Teams;

/// <summary>
/// What the two computers of a team move hash and sign with their long-lived keys, and the strict reading of the values that
/// travel between them. A form is the label in ASCII with no length, then every field as 4 bytes big-endian length plus bytes;
/// text is UTF-8. Keys are ECDSA P-256 as SubjectPublicKeyInfo with an uncompressed point, signatures are in the IEEE P1363
/// form over SHA-256. Never put a key, a hash, a random value or a signature in a log line or an error.
/// </summary>
public static partial class TeamMoveSign
{
    public const string CommitLabel = "yawble-move-commit/1";
    public const string PairLabel = "yawble-move-pair/1";
    public const string PackageSignatureLabel = "yawble-move-package/1";
    public const string SecretsKeyLabel = "yawble-move-secretskey/1";
    public const string ReceiptLabel = "yawble-move-receipt/1";

    /// <summary>The size of a public key: a computer's long-lived key, and a move's one-time key.</summary>
    public const int KeyBytes = TeamMoveCheck.KeyBytes;

    /// <summary>The size of a challenge, of the source's random value, of a commit and of a package's hash.</summary>
    public const int RandomBytes = 32;

    public const int SignatureBytes = 64;

    /// <summary>The length of a computer's ID as it travels: 50 bits in Base32. A window shows it in 2 groups of 5.</summary>
    public const int DeviceIdLength = 10;

    // SubjectPublicKeyInfo of an uncompressed P-256 point up to and with the point's 04: any other curve or encoding differs here.
    private static ReadOnlySpan<byte> KeyHead =>
        [0x30, 0x59, 0x30, 0x13, 0x06, 0x07, 0x2A, 0x86, 0x48, 0xCE, 0x3D, 0x02, 0x01, 0x06, 0x08, 0x2A, 0x86, 0x48, 0xCE, 0x3D, 0x03, 0x01, 0x07, 0x03, 0x42, 0x00, 0x04];

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{1,64}\z")]
    private static partial Regex ComputerIdShape();

    // ---------------------------------------------------------------- reading

    /// <summary>A public key from its wire form (124 characters of base64), or null when it is no P-256 key of that form.</summary>
    public static byte[]? PublicKey(string? base64) =>
        Decode(base64, KeyBytes) is { } key && IsPublicKey(key) ? key : null;

    /// <summary>A challenge, a source's random value or a commit from its wire form (44 characters), or null.</summary>
    public static byte[]? Random(string? base64) => Decode(base64, RandomBytes);

    /// <summary>A signature or a receipt from its wire form (88 characters), or null.</summary>
    public static byte[]? Signature(string? base64) => Decode(base64, SignatureBytes);

    /// <summary>Whether a text can be the cloud's id of a computer.</summary>
    public static bool IsComputerId(string? id) => id is not null && ComputerIdShape().IsMatch(id);

    // Only the one way of writing the bytes counts: no spaces, no missing padding, no stray bits in the last character.
    private static byte[]? Decode(string? text, int length)
    {
        if (text is null || text.Length != (length + 2) / 3 * 4) return null;
        var bytes = new byte[length + 2];
        if (!Convert.TryFromBase64String(text, bytes, out var written) || written != length) return null;
        var exact = bytes[..length];
        return string.Equals(Convert.ToBase64String(exact), text, StringComparison.Ordinal) ? exact : null;
    }

    internal static bool IsPublicKey(ReadOnlySpan<byte> key)
    {
        if (key.Length != KeyBytes || !key.StartsWith(KeyHead)) return false;
        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(key, out var read);
            return read == KeyBytes;
        }
        catch (Exception e) when (e is CryptographicException or PlatformNotSupportedException)
        {
            // The point is not on the curve: Windows says the curve is not supported.
            return false;
        }
    }

    // ---------------------------------------------------------------- who a key is

    /// <summary>SHA-256 (hex, lower case) of a public key: what a computer is remembered by.</summary>
    public static string Fingerprint(ReadOnlySpan<byte> publicKey) => Convert.ToHexStringLower(SHA256.HashData(Key(publicKey, nameof(publicKey))));

    /// <summary>The ID a person is shown for a computer: the first 50 bits of the fingerprint in Base32.</summary>
    public static string DeviceId(ReadOnlySpan<byte> publicKey) => TeamMoveCheck.Base32(SHA256.HashData(Key(publicKey, nameof(publicKey))), DeviceIdLength);

    // ---------------------------------------------------------------- the forms

    /// <summary>What the source commits to before it sees the target's challenge.</summary>
    public static byte[] Commit(string moveId, ReadOnlySpan<byte> sourceKey, ReadOnlySpan<byte> sourceRandom) =>
        SHA256.HashData(CommitForm(moveId, sourceKey, sourceRandom));

    /// <summary>The code both windows show at a comparison: 20 characters, as the other codes of a move.</summary>
    public static string PairCode(string moveId, ReadOnlySpan<byte> sourceKey, ReadOnlySpan<byte> sourceRandom,
        ReadOnlySpan<byte> targetKey, ReadOnlySpan<byte> challenge) =>
        TeamMoveCheck.Base32(SHA256.HashData(PairForm(moveId, sourceKey, sourceRandom, targetKey, challenge)), TeamMoveCheck.CodeLength);

    internal static byte[] CommitForm(string moveId, ReadOnlySpan<byte> sourceKey, ReadOnlySpan<byte> sourceRandom)
    {
        using var form = Start(CommitLabel, moveId);
        Field(form, Key(sourceKey, nameof(sourceKey)));
        Field(form, Bytes32(sourceRandom, nameof(sourceRandom)));
        return form.ToArray();
    }

    internal static byte[] PairForm(string moveId, ReadOnlySpan<byte> sourceKey, ReadOnlySpan<byte> sourceRandom,
        ReadOnlySpan<byte> targetKey, ReadOnlySpan<byte> challenge)
    {
        using var form = Start(PairLabel, moveId);
        Field(form, Key(sourceKey, nameof(sourceKey)));
        Field(form, Bytes32(sourceRandom, nameof(sourceRandom)));
        Field(form, Key(targetKey, nameof(targetKey)));
        Field(form, Bytes32(challenge, nameof(challenge)));
        return form.ToArray();
    }

    /// <summary>What the source signs for the package it made. The target gives the hash it computed itself.</summary>
    public static byte[] PackageForm(string moveId, bool creates, Guid teamUid, ReadOnlySpan<byte> sourceKey,
        ReadOnlySpan<byte> targetKey, ReadOnlySpan<byte> challenge, ReadOnlySpan<byte> packageSha256)
    {
        using var form = Bound(PackageSignatureLabel, moveId, creates, teamUid, sourceKey, targetKey, challenge);
        Field(form, Bytes32(packageSha256, nameof(packageSha256)));
        return form.ToArray();
    }

    /// <summary>What the target signs for the one-time key it wants the secrets sealed to.</summary>
    public static byte[] SecretsKeyForm(string moveId, bool creates, Guid teamUid, ReadOnlySpan<byte> sourceKey,
        ReadOnlySpan<byte> targetKey, ReadOnlySpan<byte> challenge, ReadOnlySpan<byte> oneTimeKey)
    {
        using var form = Bound(SecretsKeyLabel, moveId, creates, teamUid, sourceKey, targetKey, challenge);
        Field(form, Key(oneTimeKey, nameof(oneTimeKey)));
        return form.ToArray();
    }

    /// <summary>What the target signs once the package passed its check.</summary>
    public static byte[] ReceiptForm(string moveId, ReadOnlySpan<byte> sourceKey, ReadOnlySpan<byte> targetKey, ReadOnlySpan<byte> packageSha256)
    {
        using var form = Start(ReceiptLabel, moveId);
        Field(form, Key(sourceKey, nameof(sourceKey)));
        Field(form, Key(targetKey, nameof(targetKey)));
        Field(form, Bytes32(packageSha256, nameof(packageSha256)));
        return form.ToArray();
    }

    /// <summary>Whether <paramref name="signature"/> is the signature of <paramref name="form"/> by the holder of <paramref name="publicKey"/>. Never throws for bad values.</summary>
    public static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> form, ReadOnlySpan<byte> signature)
    {
        if (signature.Length != SignatureBytes || !IsPublicKey(publicKey)) return false;
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportSubjectPublicKeyInfo(publicKey, out _);
        return ecdsa.VerifyData(form, signature, HashAlgorithmName.SHA256);
    }

    private static MemoryStream Bound(string label, string moveId, bool creates, Guid teamUid,
        ReadOnlySpan<byte> sourceKey, ReadOnlySpan<byte> targetKey, ReadOnlySpan<byte> challenge)
    {
        var source = Key(sourceKey, nameof(sourceKey));
        var target = Key(targetKey, nameof(targetKey));
        var random = Bytes32(challenge, nameof(challenge));
        var form = Start(label, moveId);
        Field(form, Encoding.UTF8.GetBytes(TeamMoveCheck.KindOf(creates)));
        Field(form, Encoding.UTF8.GetBytes(teamUid.ToString("D")));
        Field(form, source);
        Field(form, target);
        Field(form, random);
        return form;
    }

    private static MemoryStream Start(string label, string moveId)
    {
        ArgumentException.ThrowIfNullOrEmpty(moveId);
        var form = new MemoryStream();
        form.Write(Encoding.ASCII.GetBytes(label));
        Field(form, Encoding.UTF8.GetBytes(moveId));
        return form;
    }

    private static void Field(MemoryStream form, ReadOnlySpan<byte> bytes) => TeamMoveCheck.Field(form, bytes);

    private static ReadOnlySpan<byte> Key(ReadOnlySpan<byte> key, string name) =>
        key.Length == KeyBytes ? key : throw new ArgumentException($"a public key is {KeyBytes} bytes", name);

    private static ReadOnlySpan<byte> Bytes32(ReadOnlySpan<byte> value, string name) =>
        value.Length == RandomBytes ? value : throw new ArgumentException($"this value is {RandomBytes} bytes", name);
}
