using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Konscious.Security.Cryptography;
using Yawble.Core.Bus;

namespace Yawble.Core.Teams;

/// <summary>One secret carried in a team export or move. <see cref="Kind"/> is "teamEnv", "connection" or "integrationToken".</summary>
/// <param name="Name">A team variable's name, or the Connection's name.</param>
/// <param name="Ref">Empty for a team variable; the secret field's key for a Connection or an integration token.</param>
public sealed record SecretItem(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("ref")] string Ref,
    [property: JsonPropertyName("value")] string Value)
{
    public const string TeamEnvKind = "teamEnv";
    public const string ConnectionKind = "connection";
    public const string IntegrationTokenKind = "integrationToken";

    /// <summary>
    /// A non-secret variable of an MCP server whose value the cleaning dropped from <c>setup.json</c>; carried only in a move that creates, with the
    /// server's name in <see cref="Name"/> and the variable's name in <see cref="Ref"/>. Today's restore lists it to set again and writes nothing.
    /// </summary>
    public const string McpEnvKind = "mcpEnv";

    /// <summary>The item as the audit and the "set again" lists name it: never the value.</summary>
    public string Label => Ref.Length == 0 ? Name : Name + "/" + Ref;

    public override string ToString() => $"{Kind} {Label}";
}

/// <summary>A one-time key pair for a move: <see cref="PublicKey"/> goes to the source, <see cref="PrivateKey"/> stays on this computer.</summary>
/// <param name="PublicKey">Base64 of the SubjectPublicKeyInfo of an ECDH P-256 key.</param>
/// <param name="PrivateKey">Base64 of the PKCS#8 private key.</param>
public sealed record SecretRecipient(string PublicKey, string PrivateKey)
{
    public override string ToString() => "SecretRecipient(" + PublicKey + ")";
}

/// <summary>The SHA-256 (lowercase hex) of the exact bytes of a package's <c>setup.json</c> and <c>manifest.json</c> entries, sealed with the secrets.</summary>
public sealed record SealHashes(string SetupSha256, string ManifestSha256)
{
    /// <summary>The fixed word sealed in place of the setup hash by a package that has no <c>setup.json</c>.</summary>
    public const string NoSetup = "none";

    public static SealHashes Of(byte[]? setupBytes, byte[] manifestBytes) => new(setupBytes is null ? NoSetup : SecretSeal.Sha256Hex(setupBytes), SecretSeal.Sha256Hex(manifestBytes));
}

/// <summary>What a sealed entry holds once opened: the secrets, and the hashes of the package's settings when it was sealed with them (null: the bare list).</summary>
public sealed record SealedPayload(IReadOnlyList<SecretItem> Items, SealHashes? Hashes)
{
    public override string ToString() => $"SealedPayload({Items.Count} items, hashes {(Hashes is null ? "absent" : "present")})";
}

/// <summary>The answer of <see cref="SecretSeal.CompareHashes"/>.</summary>
public enum HashCheck
{
    /// <summary>Both entries hash to what was sealed.</summary>
    Equal,
    /// <summary>A hash was sealed and at least one entry differs (or is missing).</summary>
    Different,
    /// <summary>The payload carries no hashes (a bare list): nothing to compare.</summary>
    HashMissing,
}

/// <summary>
/// The secrets entry of a team export (<c>secrets.sealed</c>): one JSON object holding the secrets sealed with AES-256-GCM.
/// The header (every field but ct and tag) is the GCM additional data, so an edit to any header field, to the ciphertext or
/// to the tag fails authentication. Two ways to seal:
/// <list type="bullet">
/// <item>Passphrase (a file export): <c>{"v":1,"kdf":"argon2id","m":65536,"t":3,"p":1,"salt":b64(16),"nonce":b64(12),"ct":b64,"tag":b64}</c>,
/// the 32-byte key is Argon2id(passphrase, salt) with m in KiB. The parameters are read from the header on open, bounded.</item>
/// <item>Destination key (a cloud move): ECDH P-256, the platform's equivalent of X25519.
/// <c>{"v":1,"kdf":"ecdh-p256-hkdf-sha256","epk":b64,"nonce":b64,"ct":b64,"tag":b64}</c>: epk is the ephemeral public key (SubjectPublicKeyInfo),
/// the key is HKDF-SHA256 over the shared secret with info "yawble-move-secrets-v1" and the move id as salt.</item>
/// </list>
/// An open that fails for a wrong passphrase, a wrong key or a changed entry throws one <see cref="BusRefusal"/> with code
/// <see cref="WrongKeyCode"/>: nothing says which. The plain payload is a JSON list of <see cref="SecretItem"/>.
/// </summary>
public static class SecretSeal
{
    public const string WrongKeyCode = "secrets_wrong_key";
    public const string PassphraseShortCode = "passphrase_too_short";
    public const string WrongKeyMessage = "The passphrase is wrong, or the secrets were changed.";
    public const int MinPassphraseLength = 12;

    public const string PassphraseKdf = "argon2id";
    public const string RecipientKdf = "ecdh-p256-hkdf-sha256";
    public const string HkdfInfo = "yawble-move-secrets-v1";

    public const int DefaultMemoryKiB = 65536;
    public const int DefaultIterations = 3;
    public const int DefaultParallelism = 1;
    /// <summary>
    /// The most an entry may ask Argon2id for on open: 256 MiB (in KiB), 4 passes and 4 lanes. Four times the default memory,
    /// so a hostile file cannot make every passphrase check costly, while entries sealed with the defaults still open.
    /// </summary>
    public const int MaxMemoryKiB = 256 * 1024;
    public const int MaxIterations = 4;
    public const int MaxParallelism = 4;

    private const int KeyBytes = 32;
    private const int SaltBytes = 16;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = null };

    /// <summary>A new one-time key pair for a move.</summary>
    public static SecretRecipient NewRecipient()
    {
        using var key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var priv = key.ExportPkcs8PrivateKey();
        try { return new SecretRecipient(Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()), Convert.ToBase64String(priv)); }
        finally { CryptographicOperations.ZeroMemory(priv); }
    }

    /// <summary>Whether the text is a base64 SubjectPublicKeyInfo of a P-256 key (a move's destination key).</summary>
    public static bool IsRecipientKey(string? spkiBase64)
    {
        if (string.IsNullOrEmpty(spkiBase64)) return false;
        try { using var k = ImportPublic(spkiBase64); return true; }
        // A point that is not on the curve: Windows says the curve is not supported.
        catch (Exception e) when (e is FormatException or CryptographicException or ArgumentException or PlatformNotSupportedException) { return false; }
    }

    /// <summary>Seals the items under a passphrase. A passphrase shorter than <see cref="MinPassphraseLength"/> (or none) is refused with code passphrase_too_short.</summary>
    public static string SealWithPassphrase(IReadOnlyList<SecretItem> items, string? passphrase, SealHashes? hashes = null) =>
        SealWithPassphrase(items, passphrase, DefaultMemoryKiB, DefaultIterations, DefaultParallelism, hashes);

    /// <summary>The same with chosen Argon2id costs; for tests that must stay fast. With <paramref name="hashes"/> the payload is the object that binds the package's settings.</summary>
    internal static string SealWithPassphrase(IReadOnlyList<SecretItem> items, string? passphrase, int memoryKiB, int iterations, int parallelism, SealHashes? hashes = null)
    {
        if (passphrase is null || passphrase.Length < MinPassphraseLength)
            throw new BusRefusal(PassphraseShortCode, $"The passphrase must be at least {MinPassphraseLength} characters.");
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        var aad = PassphraseHeader(memoryKiB, iterations, parallelism, salt, nonce);
        var key = Derive(passphrase, salt, memoryKiB, iterations, parallelism);
        return Encrypt(items, hashes, key, nonce, aad, (salt, memoryKiB, iterations, parallelism));
    }

    /// <summary>Opens a passphrase-sealed entry. A wrong passphrase or any change to the entry throws code secrets_wrong_key.</summary>
    public static IReadOnlyList<SecretItem> OpenWithPassphrase(string sealedEntry, string? passphrase) => OpenPayloadWithPassphrase(sealedEntry, passphrase).Items;

    /// <summary>Opens a passphrase-sealed entry of either payload form: the bare list, or the object that carries the settings' hashes.</summary>
    public static SealedPayload OpenPayloadWithPassphrase(string sealedEntry, string? passphrase)
    {
        try
        {
            if (passphrase is null) throw Wrong();
            var o = Parse(sealedEntry, "v", "kdf", "m", "t", "p", "salt", "nonce", "ct", "tag");
            if (o["v"]?.GetValue<int>() != 1 || o["kdf"]?.GetValue<string>() != PassphraseKdf) throw Wrong();
            var m = o["m"]!.GetValue<int>();
            var t = o["t"]!.GetValue<int>();
            var p = o["p"]!.GetValue<int>();
            if (p < 1 || p > MaxParallelism || t < 1 || t > MaxIterations || m > MaxMemoryKiB || m < 8 * p) throw Wrong();
            var salt = Bytes(o, "salt", SaltBytes);
            var nonce = Bytes(o, "nonce", NonceBytes);
            var aad = PassphraseHeader(m, t, p, salt, nonce);
            var key = Derive(passphrase, salt, m, t, p);
            return Decrypt(o, key, nonce, aad);
        }
        catch (Exception e) when (e is FormatException or JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException
            or NullReferenceException or OverflowException or CryptographicException)
        {
            throw Wrong();
        }
    }

    /// <summary>Seals the items to a move's destination key (<see cref="SecretRecipient.PublicKey"/>); the move id is the HKDF salt.</summary>
    public static string SealToRecipient(IReadOnlyList<SecretItem> items, string recipientPublicKey, string moveId, SealHashes? hashes = null)
    {
        using var eph = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        using var theirs = ImportPublic(recipientPublicKey);
        var shared = eph.DeriveRawSecretAgreement(theirs.PublicKey);
        var key = Hkdf(shared, moveId);
        var epk = eph.ExportSubjectPublicKeyInfo();
        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        var aad = RecipientHeader(epk, nonce);
        var plain = Serialize(items, hashes);
        var ct = new byte[plain.Length];
        var tag = new byte[TagBytes];
        try
        {
            using var aes = new AesGcm(key, TagBytes);
            aes.Encrypt(nonce, plain, ct, tag, aad);
        }
        finally { CryptographicOperations.ZeroMemory(key); CryptographicOperations.ZeroMemory(plain); }
        return new JsonObject
        {
            ["v"] = 1, ["kdf"] = RecipientKdf, ["epk"] = Convert.ToBase64String(epk),
            ["nonce"] = Convert.ToBase64String(nonce), ["ct"] = Convert.ToBase64String(ct), ["tag"] = Convert.ToBase64String(tag),
        }.ToJsonString();
    }

    /// <summary>Opens an entry sealed to a destination key with its private key (<see cref="SecretRecipient.PrivateKey"/>). Wrong key or a changed entry: code secrets_wrong_key.</summary>
    public static IReadOnlyList<SecretItem> OpenFromRecipient(string sealedEntry, string? recipientPrivateKey, string moveId) =>
        OpenPayloadFromRecipient(sealedEntry, recipientPrivateKey, moveId).Items;

    /// <summary>Opens an entry sealed to a destination key, of either payload form (see <see cref="OpenPayloadWithPassphrase"/>).</summary>
    public static SealedPayload OpenPayloadFromRecipient(string sealedEntry, string? recipientPrivateKey, string moveId)
    {
        try
        {
            if (recipientPrivateKey is null) throw Wrong();
            var o = Parse(sealedEntry, "v", "kdf", "epk", "nonce", "ct", "tag");
            if (o["v"]?.GetValue<int>() != 1 || o["kdf"]?.GetValue<string>() != RecipientKdf) throw Wrong();
            var epk = Convert.FromBase64String(o["epk"]!.GetValue<string>());
            var nonce = Bytes(o, "nonce", NonceBytes);
            var aad = RecipientHeader(epk, nonce);
            using var theirs = ImportPublic(Convert.ToBase64String(epk));
            using var mine = ECDiffieHellman.Create();
            var pkcs8 = Convert.FromBase64String(recipientPrivateKey);
            try { mine.ImportPkcs8PrivateKey(pkcs8, out _); }
            finally { CryptographicOperations.ZeroMemory(pkcs8); }
            if (mine.KeySize != 256) throw Wrong();
            var key = Hkdf(mine.DeriveRawSecretAgreement(theirs.PublicKey), moveId);
            return Decrypt(o, key, nonce, aad);
        }
        catch (Exception e) when (e is FormatException or JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException
            or NullReferenceException or OverflowException or CryptographicException)
        {
            throw Wrong();
        }
    }

    private static BusRefusal Wrong() => new(WrongKeyCode, WrongKeyMessage);

    private static ECDiffieHellman ImportPublic(string spkiBase64)
    {
        var key = ECDiffieHellman.Create();
        try
        {
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(spkiBase64), out _);
            if (key.KeySize != 256) throw new CryptographicException("not a P-256 key");
            return key;
        }
        catch { key.Dispose(); throw; }
    }

    private static byte[] Hkdf(byte[] shared, string moveId)
    {
        try { return HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, KeyBytes, Encoding.UTF8.GetBytes(moveId), Encoding.UTF8.GetBytes(HkdfInfo)); }
        finally { CryptographicOperations.ZeroMemory(shared); }
    }

    private static byte[] Derive(string passphrase, byte[] salt, int memoryKiB, int iterations, int parallelism)
    {
        var pw = Encoding.UTF8.GetBytes(passphrase);
        try
        {
            using var argon = new Argon2id(pw) { Salt = salt, MemorySize = memoryKiB, Iterations = iterations, DegreeOfParallelism = parallelism };
            return argon.GetBytes(KeyBytes);
        }
        finally { CryptographicOperations.ZeroMemory(pw); }
    }

    // The header as the additional data: built from the parsed values in a fixed order, so the text a writer chose does not matter.
    private static byte[] PassphraseHeader(int m, int t, int p, byte[] salt, byte[] nonce) =>
        Encoding.UTF8.GetBytes($"{{\"v\":1,\"kdf\":\"{PassphraseKdf}\",\"m\":{m},\"t\":{t},\"p\":{p},\"salt\":\"{Convert.ToBase64String(salt)}\",\"nonce\":\"{Convert.ToBase64String(nonce)}\"}}");

    private static byte[] RecipientHeader(byte[] epk, byte[] nonce) =>
        Encoding.UTF8.GetBytes($"{{\"v\":1,\"kdf\":\"{RecipientKdf}\",\"epk\":\"{Convert.ToBase64String(epk)}\",\"nonce\":\"{Convert.ToBase64String(nonce)}\"}}");

    private static string Encrypt(IReadOnlyList<SecretItem> items, SealHashes? hashes, byte[] key, byte[] nonce, byte[] aad, (byte[] Salt, int M, int T, int P) h)
    {
        var plain = Serialize(items, hashes);
        var ct = new byte[plain.Length];
        var tag = new byte[TagBytes];
        try
        {
            using var aes = new AesGcm(key, TagBytes);
            aes.Encrypt(nonce, plain, ct, tag, aad);
        }
        finally { CryptographicOperations.ZeroMemory(key); CryptographicOperations.ZeroMemory(plain); }
        return new JsonObject
        {
            ["v"] = 1, ["kdf"] = PassphraseKdf, ["m"] = h.M, ["t"] = h.T, ["p"] = h.P,
            ["salt"] = Convert.ToBase64String(h.Salt), ["nonce"] = Convert.ToBase64String(nonce),
            ["ct"] = Convert.ToBase64String(ct), ["tag"] = Convert.ToBase64String(tag),
        }.ToJsonString();
    }

    private static SealedPayload Decrypt(JsonObject o, byte[] key, byte[] nonce, byte[] aad)
    {
        var ct = Convert.FromBase64String(o["ct"]!.GetValue<string>());
        var tag = Bytes(o, "tag", TagBytes);
        var plain = new byte[ct.Length];
        try
        {
            using var aes = new AesGcm(key, TagBytes);
            aes.Decrypt(nonce, ct, tag, plain, aad);
            return ReadPayload(plain);
        }
        finally { CryptographicOperations.ZeroMemory(key); CryptographicOperations.ZeroMemory(plain); }
    }

    /// <summary>The bare list, or the object with exactly items, setupSha256 and manifestSha256 (each hash 64 lowercase hex characters).</summary>
    private static SealedPayload ReadPayload(byte[] plain)
    {
        var root = JsonNode.Parse(plain);
        if (root is JsonArray) return new SealedPayload(JsonSerializer.Deserialize<List<SecretItem>>(plain, Json) ?? throw Wrong(), null);
        if (root is not JsonObject o || o.Count != 3 || o["items"] is not JsonArray list) throw Wrong();
        var setup = HashField(o, "setupSha256", allowNone: true);
        var manifest = HashField(o, "manifestSha256");
        return new SealedPayload(list.Deserialize<List<SecretItem>>(Json) ?? throw Wrong(), new SealHashes(setup, manifest));
    }

    private static string HashField(JsonObject o, string field, bool allowNone = false)
    {
        var s = o[field] is JsonValue v && v.TryGetValue<string>(out var text) ? text : throw Wrong();
        return IsHash(s) || (allowNone && s == SealHashes.NoSetup) ? s : throw Wrong();
    }

    private static bool IsHash(string s) => s.Length == 64 && s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static byte[] Serialize(IReadOnlyList<SecretItem> items, SealHashes? hashes)
    {
        if (hashes is null) return JsonSerializer.SerializeToUtf8Bytes(items, Json);
        if (!(IsHash(hashes.SetupSha256) || hashes.SetupSha256 == SealHashes.NoSetup) || !IsHash(hashes.ManifestSha256)) throw new ArgumentException("A hash is 64 lowercase hex characters.", nameof(hashes));
        return JsonSerializer.SerializeToUtf8Bytes(new JsonObject
        {
            ["items"] = JsonSerializer.SerializeToNode(items, Json),
            ["setupSha256"] = hashes.SetupSha256,
            ["manifestSha256"] = hashes.ManifestSha256,
        }, Json);
    }

    /// <summary>The lowercase hex SHA-256 of the bytes.</summary>
    public static string Sha256Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    /// <summary>
    /// Compares the hashes a payload was sealed with to the exact (uncompressed) bytes of the entries now in the package:
    /// <see cref="HashCheck.Equal"/>, <see cref="HashCheck.Different"/> (one byte changed in either, or an entry missing), or
    /// <see cref="HashCheck.HashMissing"/> (a bare list holds none). Never throws on the bytes.
    /// </summary>
    public static HashCheck CompareHashes(SealedPayload payload, byte[]? setupBytes, byte[]? manifestBytes)
    {
        if (payload.Hashes is not { } h) return HashCheck.HashMissing;
        if (manifestBytes is null) return HashCheck.Different;
        // The word stands for a package without setup.json: equal only when the package has none; a hash is never equal to a missing file.
        var none = h.SetupSha256 == SealHashes.NoSetup;
        if (none != (setupBytes is null)) return HashCheck.Different;
        var a = setupBytes is null || CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(h.SetupSha256), Encoding.ASCII.GetBytes(Sha256Hex(setupBytes)));
        var b = CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(h.ManifestSha256), Encoding.ASCII.GetBytes(Sha256Hex(manifestBytes)));
        return a && b ? HashCheck.Equal : HashCheck.Different;
    }

    /// <summary>Parses the entry as one object holding exactly the named fields (an added or missing field is a change).</summary>
    private static JsonObject Parse(string entry, params string[] fields)
    {
        var o = JsonNode.Parse(entry) as JsonObject ?? throw Wrong();
        if (o.Count != fields.Length || fields.Any(f => !o.ContainsKey(f))) throw Wrong();
        return o;
    }

    private static byte[] Bytes(JsonObject o, string field, int length)
    {
        var b = Convert.FromBase64String(o[field]!.GetValue<string>());
        return b.Length == length ? b : throw Wrong();
    }
}
