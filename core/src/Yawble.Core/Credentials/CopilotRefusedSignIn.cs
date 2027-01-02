using System.Security.Cryptography;
using System.Text;

namespace Yawble.Core.Credentials;

/// <summary>
/// The Copilot sign-in GitHub last refused, so the window can say it has expired. Only a hash of the refused token is
/// held, in memory: never the token, and neither is logged or sent.
/// </summary>
internal sealed class CopilotRefusedSignIn
{
    private static readonly CopilotRefusedSignIn s_process = new();

    // A replacement lives in the setting test's own async flow, so tests that replace it can run side by side.
    private static readonly AsyncLocal<CopilotRefusedSignIn?> s_test = new();

    public static CopilotRefusedSignIn Current
    {
        get => s_test.Value ?? s_process;
        set => s_test.Value = value;
    }

    private byte[]? _hash;

    /// <summary>Whether a refusal is remembered at all: without one nobody needs to read the token.</summary>
    public bool Any => Volatile.Read(ref _hash) is not null;

    /// <summary>GitHub refused <paramref name="token"/>, the one that was sent to it.</summary>
    public void Refused(string token) => Volatile.Write(ref _hash, Hash(token));

    /// <summary>GitHub accepted <paramref name="token"/>: a refusal of it is over.</summary>
    public void Accepted(string token)
    {
        if (Volatile.Read(ref _hash) is { } held && held.AsSpan().SequenceEqual(Hash(token)))
            Interlocked.CompareExchange(ref _hash, null, held);
    }

    /// <summary>Whether the stored token is the refused one. Another one ends the refusal: the person signed in again.</summary>
    public bool StillHolds(string stored)
    {
        if (Volatile.Read(ref _hash) is not { } held) return false;
        if (held.AsSpan().SequenceEqual(Hash(stored))) return true;
        Interlocked.CompareExchange(ref _hash, null, held);
        return false;
    }

    private static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));
}
