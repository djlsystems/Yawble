using System.Security.Cryptography;
using Yawble.Core.Bus;

namespace Yawble.Core.Teams;

/// <summary>
/// How an export seals the team's secrets: with a passphrase (a file export), or to a move's destination key. Neither value is
/// ever shown: <see cref="ToString"/> names the form only, so a log line that prints it leaks nothing.
/// </summary>
/// <param name="Passphrase">A file export's passphrase (at least <see cref="SecretSeal.MinPassphraseLength"/> characters).</param>
/// <param name="RecipientKey">A move's destination key (base64 SubjectPublicKeyInfo).</param>
/// <param name="MoveId">The move the key belongs to (the HKDF salt).</param>
public sealed record ExportSecrets(string? Passphrase, string? RecipientKey = null, string? MoveId = null)
{
    public override string ToString() => RecipientKey is null ? "ExportSecrets(passphrase)" : "ExportSecrets(destination key)";

    /// <summary>Refuses a passphrase that is missing or too short (<c>passphrase_too_short</c>) and a destination key that is not a P-256 key (<c>no_secrets_key</c>).</summary>
    public void Check()
    {
        if (RecipientKey is not null)
        {
            if (!SecretSeal.IsRecipientKey(RecipientKey) || string.IsNullOrEmpty(MoveId))
                throw new BusRefusal("no_secrets_key", "The destination's key for the secrets is not valid.");
            return;
        }
        if (Passphrase is null || Passphrase.Length < SecretSeal.MinPassphraseLength)
            throw new BusRefusal(SecretSeal.PassphraseShortCode, $"The passphrase must be at least {SecretSeal.MinPassphraseLength} characters.");
    }

    /// <summary>
    /// True when the sealed payload is to carry the hashes of the package's <c>setup.json</c> and <c>manifest.json</c> (the object form,
    /// for a move that creates). False: the bare list, as every export has always written it.
    /// </summary>
    public bool BindsHashes { get; init; }

    /// <summary>True for a move that creates: the OAuth sign-ins are not carried (<see cref="TeamSecrets.Collect"/>). False: they are, as in a file.</summary>
    public bool LeaveOutSignIns { get; init; }

    internal string Seal(IReadOnlyList<SecretItem> items, SealHashes? hashes = null) => RecipientKey is not null
        ? SecretSeal.SealToRecipient(items, RecipientKey, MoveId!, hashes)
        : SecretSeal.SealWithPassphrase(items, Passphrase, hashes);
}

/// <summary>
/// What an import does with the secrets a package holds: opens them with the passphrase, or with the move's private key, or
/// leaves them out (<paramref name="WithoutSecrets"/>: every one is listed as to be set again). Never printed.
/// </summary>
/// <param name="Via">"file" or "move": how the secrets arrived, for the audit lines.</param>
/// <param name="From">The computer or file they came from, for the audit lines.</param>
public sealed record ImportSecrets(string? Passphrase = null, bool WithoutSecrets = false, string? RecipientPrivateKey = null, string? MoveId = null,
    string Via = TeamSecrets.ViaFile, string? From = null)
{
    public override string ToString() => WithoutSecrets ? "ImportSecrets(without)" : "ImportSecrets(key)";

    internal IReadOnlyList<SecretItem> Open(string sealedEntry) => OpenPayload(sealedEntry).Items;

    /// <summary>Opens the entry in either payload form; the hashes are there only when the package was sealed with them.</summary>
    internal SealedPayload OpenPayload(string sealedEntry) => RecipientPrivateKey is not null
        ? SecretSeal.OpenPayloadFromRecipient(sealedEntry, RecipientPrivateKey, MoveId ?? "")
        : SecretSeal.OpenPayloadWithPassphrase(sealedEntry, Passphrase);
}

/// <summary>The secrets as an export carries them: the sealed entry, and the names it holds (never a value; for the manifest).</summary>
public sealed record PackagedSecrets(string Entry, IReadOnlyList<(string Kind, string Name, string Ref)> Names)
{
    /// <summary>
    /// Set instead of a ready <see cref="Entry"/> when the payload binds the package's hashes: the export writes <c>setup.json</c> and
    /// <c>manifest.json</c> first, hashes those exact bytes, then calls this to seal last (the manifest holds no hash of the sealed entry). The second
    /// argument is the non-secret values the setup's cleaning dropped (a Connection's field, an MCP server's variable), read by the export from the same
    /// database: they join the secrets in the sealed payload. Answers null when there is nothing to seal.
    /// </summary>
    public Func<SealHashes, IReadOnlyList<SecretItem>, string?>? SealWith { get; init; }
}

/// <summary>What importing a package did with its secrets, by name only.</summary>
/// <param name="Restored">Names written into this computer's own stores.</param>
/// <param name="SetAgain">Names the person must set again.</param>
/// <param name="SignInAgain">"sign in again: name" for each integration token that failed its test call.</param>
public sealed record ImportedSecrets(IReadOnlyList<string> Restored, IReadOnlyList<string> SetAgain, IReadOnlyList<string> SignInAgain)
{
    public static readonly ImportedSecrets None = new([], [], []);

    /// <summary>Names this computer already had a value for, left as they were: a copy never overwrites a Connection or sign-in.</summary>
    public IReadOnlyList<string> Kept { get; init; } = [];

    /// <summary><see cref="SetAgain"/> with each one's kind, name and field, for the "Ready on this computer" checklist.</summary>
    public IReadOnlyList<SecretToSet> SetAgainItems { get; init; } = [];
}

/// <summary>One secret by name only: its <see cref="SecretItem"/> kind, the variable or Connection it belongs to, and the Connection field (empty for a variable).</summary>
public sealed record SecretToSet(string Kind, string Name, string Ref)
{
    public string Label => Ref.Length == 0 ? Name : Name + "/" + Ref;

    /// <summary>Why it is left to the person, in plain words, when the reason is one the person can act on (empty otherwise). Never a value.</summary>
    public string Why { get; init; } = "";

    // The reason is no part of which secret this is: the same secret listed with and without one is one item.
    public bool Equals(SecretToSet? other) => other is not null && Kind == other.Kind && Name == other.Name && Ref == other.Ref;

    public override int GetHashCode() => HashCode.Combine(Kind, Name, Ref);
}
