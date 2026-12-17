using System.Security.Cryptography;
using System.Text;

namespace Yawble.Core.Teams;

/// <summary>
/// The parts of a team move's package as the cloud stores them: the plaintext file cut in 4 MiB pieces, each sealed with
/// AES-256-GCM under the move's content key. A stored part is nonce (12) + ciphertext + tag (16), so at most 4 MiB + 28
/// bytes, under the cloud's limit of 4 MiB + 64. The part number and the part count are authenticated, so a part cannot be
/// moved to another place or the package cut short without the target noticing.
/// </summary>
public static class TeamMoveParts
{
    public const int PartSize = 4 * 1024 * 1024;
    public const int Overhead = 12 + 16;
    public const int KeyBytes = 32;

    public static int PartCount(long plainBytes) => (int)Math.Max(1, (plainBytes + PartSize - 1) / PartSize);

    /// <summary>The bytes the cloud holds for a package of this size.</summary>
    public static long StoredBytes(long plainBytes) => plainBytes + (long)PartCount(plainBytes) * Overhead;

    /// <summary>The stored size of part <paramref name="n"/> (from 1).</summary>
    public static int StoredSize(long plainBytes, int n)
    {
        var count = PartCount(plainBytes);
        var plain = n < count ? PartSize : (int)(plainBytes - (long)(count - 1) * PartSize);
        return plain + Overhead;
    }

    public static byte[] NewKey() => RandomNumberGenerator.GetBytes(KeyBytes);

    private static byte[] Aad(string moveId, int n, int total) => Encoding.UTF8.GetBytes($"{moveId}|{n}|{total}");

    public static byte[] Seal(byte[] key, string moveId, int n, int total, ReadOnlySpan<byte> plain)
    {
        var stored = new byte[plain.Length + Overhead];
        var nonce = stored.AsSpan(0, 12);
        RandomNumberGenerator.Fill(nonce);
        using var gcm = new AesGcm(key, 16);
        gcm.Encrypt(nonce, plain, stored.AsSpan(12, plain.Length), stored.AsSpan(12 + plain.Length, 16), Aad(moveId, n, total));
        return stored;
    }

    /// <summary>The plaintext of a stored part; throws <see cref="CryptographicException"/> for a part that was changed or is not this one.</summary>
    public static byte[] Open(byte[] key, string moveId, int n, int total, byte[] stored)
    {
        if (stored.Length < Overhead) throw new CryptographicException("the part is too short");
        var len = stored.Length - Overhead;
        var plain = new byte[len];
        using var gcm = new AesGcm(key, 16);
        gcm.Decrypt(stored.AsSpan(0, 12), stored.AsSpan(12, len), stored.AsSpan(12 + len, 16), plain, Aad(moveId, n, total));
        return plain;
    }
}
