using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Yawble.Core.Teams;

/// <summary>
/// The codes a person compares on the two computers of a team move. A code is the first 100 bits of SHA-256 over one fixed form,
/// as 20 Base32 characters (A-Z, 2-7) without separators; a window shows them in 4 groups of 5. Both computers work it out
/// themselves, and no cloud message carries it. Never put a code or a key in a log line or an error.
/// </summary>
public static class TeamMoveCheck
{
    /// <summary>The code of the new computer's one-time key, compared before anything is paused.</summary>
    public const string KeyLabel = "yawble-move-key/2";

    /// <summary>The kind of a move that creates Connections (<c>links</c>) and of one that does not: part of the key code, so both computers must have been told the same.</summary>
    public const string KindCreates = "creates";

    public const string KindPlain = "plain";

    /// <summary>The kind a move has: whether it creates Connections.</summary>
    public static string KindOf(bool creates) => creates ? KindCreates : KindPlain;

    /// <summary>The code of the package, compared after the move.</summary>
    public const string PackageLabel = "yawble-move-check/1";

    public const int CodeLength = 20;

    /// <summary>The size of a P-256 public key as SubjectPublicKeyInfo with an uncompressed point: always the same.</summary>
    public const int KeyBytes = 91;

    private const int MaxDisplayName = 100;
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    /// <summary>
    /// The form that is hashed: the label, the move id (UTF-8) and the key each after its length (4 bytes, big-endian; a key that
    /// is absent has length 0), for a key code the kind of the move after its length too, and last, for a package only, the 32 bytes of the package's SHA-256. The lengths make sure that no
    /// two different (move id, key) pairs give the same form.
    /// </summary>
    internal static byte[] Form(string label, string moveId, ReadOnlySpan<byte> secretsKey, ReadOnlySpan<byte> packageSha256 = default, string? kind = null)
    {
        if (!packageSha256.IsEmpty && packageSha256.Length != SHA256.HashSizeInBytes)
            throw new ArgumentException("a package hash is 32 bytes", nameof(packageSha256));
        using var form = new MemoryStream();
        form.Write(Encoding.UTF8.GetBytes(label));
        Field(form, Encoding.UTF8.GetBytes(moveId));
        Field(form, secretsKey);
        if (kind is not null) Field(form, Encoding.UTF8.GetBytes(kind));
        form.Write(packageSha256);
        return form.ToArray();
    }

    /// <summary>One field of a form: its length (4 bytes, big-endian), then its bytes.</summary>
    internal static void Field(MemoryStream form, ReadOnlySpan<byte> bytes)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
        form.Write(length);
        form.Write(bytes);
    }

    /// <summary>The code of a form (see <see cref="Form"/>).</summary>
    internal static string Code(string label, string moveId, ReadOnlySpan<byte> secretsKey, ReadOnlySpan<byte> packageSha256 = default, string? kind = null) =>
        Base32(SHA256.HashData(Form(label, moveId, secretsKey, packageSha256, kind)), CodeLength);

    /// <summary>The first <paramref name="length"/> times 5 bits of a hash, in Base32 (A-Z, 2-7).</summary>
    internal static string Base32(ReadOnlySpan<byte> hash, int length)
    {
        var code = new char[length];
        int held = 0, bits = 0, next = 0;
        for (var i = 0; i < code.Length; i++)
        {
            if (bits < 5)
            {
                held = (held << 8) | hash[next++];
                bits += 8;
            }
            bits -= 5;
            code[i] = Alphabet[(held >> bits) & 31];
            held &= (1 << bits) - 1;
        }
        return new string(code);
    }

    /// <summary>The code of the new computer's one-time key for this move, with the kind of the move (whether it creates Connections).</summary>
    public static string KeyCode(string moveId, ReadOnlySpan<byte> secretsKey, bool creates) => Code(KeyLabel, moveId, secretsKey, default, KindOf(creates));

    /// <summary>
    /// The code of the package that moved, with the key its secrets were sealed to (empty when none came along). Each computer gives
    /// what it has itself: the source the key it was given and the package it made, the target the key it made and the bytes it downloaded.
    /// </summary>
    public static string PackageCode(string moveId, ReadOnlySpan<byte> secretsKey, ReadOnlySpan<byte> packageSha256)
    {
        if (packageSha256.IsEmpty) throw new ArgumentException("a package code needs the package's hash", nameof(packageSha256));
        return Code(PackageLabel, moveId, secretsKey, packageSha256);
    }

    /// <summary>A code read back from a move's record, or null when it is none (a record of an older version, or a damaged one).</summary>
    internal static string? CodeOf(System.Text.Json.Nodes.JsonNode? stored) =>
        stored is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var code) && code.Length == CodeLength && code.All(ch => Alphabet.Contains(ch)) ? code : null;

    /// <summary>The bytes of a move's one-time public key (base64), or null when it is no P-256 public key of the fixed size.</summary>
    public static byte[]? KeyOf(string? secretsKey)
    {
        if (!SecretSeal.IsRecipientKey(secretsKey)) return null;
        var bytes = Convert.FromBase64String(secretsKey!);
        return bytes.Length == KeyBytes ? bytes : null;
    }

    /// <summary>A name the cloud sent, for showing beside a code only: one with hidden characters, or that shows nothing, is not shown.</summary>
    internal static string DisplayName(string? name, string otherwise) =>
        TeamLinkSetup.ShowsNothing(name) || TeamLinkSetup.HasHiddenCharacters(name) ? otherwise : TeamLinkClean.Cut(name!.Trim(), MaxDisplayName);
}
