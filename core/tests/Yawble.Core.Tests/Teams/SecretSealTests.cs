#nullable disable warnings // JsonNode casts to string: the entries these tests read always hold the field
using System.Text;
using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

/// <summary>The secrets entry of a team export: sealed with a passphrase or to a destination key, opened by one error for every failure.</summary>
public class SecretSealTests
{
    private const string Pass = "correct horse battery";
    private const string MoveId = "move-0001";

    private static readonly IReadOnlyList<SecretItem> Items =
    [
        new(SecretItem.TeamEnvKind, "DB_PASSWORD", "", "pw-Zx9!distinct-value-1"),
        new(SecretItem.ConnectionKind, "Stripe", "token", "sk_live_distinct_value_2"),
        new(SecretItem.IntegrationTokenKind, "GitHub", "refresh_token", "gho_distinct_value_3 é€"),
    ];

    // Small Argon2id costs keep the many tamper cases fast; the default costs have their own test.
    private static string Seal(string pass = Pass) => SecretSeal.SealWithPassphrase(Items, pass, 256, 1, 1);

    private static void AssertWrongKey(Action open)
    {
        var e = Assert.Throws<BusRefusal>(open);
        Assert.Equal("secrets_wrong_key", e.Code);
        Assert.Equal("The passphrase is wrong, or the secrets were changed.", e.Message);
    }

    private static string Edit(string entry, string field, Func<JsonNode, JsonNode?> change)
    {
        var o = JsonNode.Parse(entry)!.AsObject();
        o[field] = change(o[field]!);
        return o.ToJsonString();
    }

    private static string Flip(string base64, int index)
    {
        var b = Convert.FromBase64String(base64);
        b[index] ^= 0x01;
        return Convert.ToBase64String(b);
    }

    private static bool Contains(byte[] hay, byte[] needle) => hay.AsSpan().IndexOf(needle) >= 0;

    private static void AssertNoPlainValues(string text)
    {
        var utf8 = Encoding.UTF8.GetBytes(text);
        var utf16 = Encoding.Unicode.GetBytes(text);
        foreach (var i in Items)
        {
            Assert.False(Contains(utf8, Encoding.UTF8.GetBytes(i.Value)), i.Label);
            Assert.False(Contains(utf8, Encoding.Unicode.GetBytes(i.Value)), i.Label);
            Assert.False(Contains(utf16, Encoding.UTF8.GetBytes(i.Value)), i.Label);
            Assert.False(Contains(utf16, Encoding.Unicode.GetBytes(i.Value)), i.Label);
        }
    }

    [Fact]
    public void Passphrase_RoundTrip_WithTheDefaultCosts_AndTheDocumentedHeader()
    {
        var entry = SecretSeal.SealWithPassphrase(Items, Pass);
        var o = JsonNode.Parse(entry)!.AsObject();
        Assert.Equal(["v", "kdf", "m", "t", "p", "salt", "nonce", "ct", "tag"], o.Select(p => p.Key).ToArray());
        Assert.Equal(1, (int)o["v"]!);
        Assert.Equal("argon2id", (string)o["kdf"]!);
        Assert.Equal(65536, (int)o["m"]!);
        Assert.Equal(3, (int)o["t"]!);
        Assert.Equal(1, (int)o["p"]!);
        Assert.Equal(16, Convert.FromBase64String((string)o["salt"]!).Length);
        Assert.Equal(12, Convert.FromBase64String((string)o["nonce"]!).Length);
        Assert.Equal(16, Convert.FromBase64String((string)o["tag"]!).Length);
        Assert.Equal(Items, SecretSeal.OpenWithPassphrase(entry, Pass));
    }

    [Fact]
    public void Passphrase_WrongPassphrase_IsWrongKey()
    {
        var entry = Seal();
        AssertWrongKey(() => SecretSeal.OpenWithPassphrase(entry, "correct horse batterX"));
        AssertWrongKey(() => SecretSeal.OpenWithPassphrase(entry, ""));
        AssertWrongKey(() => SecretSeal.OpenWithPassphrase(entry, null));
        Assert.Equal(Items, SecretSeal.OpenWithPassphrase(entry, Pass));
    }

    [Fact]
    public void Passphrase_TwoSeals_DifferInSaltNonceAndCiphertext()
    {
        var a = JsonNode.Parse(Seal())!.AsObject();
        var b = JsonNode.Parse(Seal())!.AsObject();
        foreach (var f in new[] { "salt", "nonce", "ct" }) Assert.NotEqual((string)a[f]!, (string)b[f]!);
    }

    [Theory]
    [InlineData("v")]
    [InlineData("kdf")]
    [InlineData("m")]
    [InlineData("t")]
    [InlineData("p")]
    [InlineData("salt")]
    [InlineData("nonce")]
    [InlineData("ct")]
    [InlineData("tag")]
    public void Passphrase_EachHeaderFieldChanged_FailsAuthentication(string field)
    {
        var entry = Seal();
        var edited = Edit(entry, field, v => v.GetValueKind() == System.Text.Json.JsonValueKind.Number ? (int)v + 1
            : field == "kdf" ? "argon2i" : Flip((string)v, 0));
        AssertWrongKey(() => SecretSeal.OpenWithPassphrase(edited, Pass));
    }

    [Fact]
    public void Passphrase_AnAddedOrMissingField_FailsAuthentication()
    {
        var entry = Seal();
        var added = JsonNode.Parse(entry)!.AsObject();
        added["extra"] = "x";
        AssertWrongKey(() => SecretSeal.OpenWithPassphrase(added.ToJsonString(), Pass));
        var missing = JsonNode.Parse(entry)!.AsObject();
        missing.Remove("p");
        AssertWrongKey(() => SecretSeal.OpenWithPassphrase(missing.ToJsonString(), Pass));
        AssertWrongKey(() => SecretSeal.OpenWithPassphrase("not json", Pass));
        AssertWrongKey(() => SecretSeal.OpenWithPassphrase("[]", Pass));
    }

    [Fact]
    public void Passphrase_EveryCiphertextByteChanged_FailsAuthentication()
    {
        var entry = Seal();
        var length = Convert.FromBase64String((string)JsonNode.Parse(entry)!["ct"]!).Length;
        for (var i = 0; i < length; i++)
        {
            var edited = Edit(entry, "ct", v => Flip((string)v, i));
            AssertWrongKey(() => SecretSeal.OpenWithPassphrase(edited, Pass));
        }
        // And a truncated or extended ciphertext.
        AssertWrongKey(() => SecretSeal.OpenWithPassphrase(Edit(entry, "ct", v => ((string)v)[..^4]), Pass));
        AssertWrongKey(() => SecretSeal.OpenWithPassphrase(Edit(entry, "ct", v => Convert.ToBase64String(Convert.FromBase64String((string)v).Append((byte)0).ToArray())), Pass));
    }

    [Fact]
    public void Passphrase_TheBounds_Are256MiB_4Passes_4Lanes()
    {
        Assert.Equal(262144, SecretSeal.MaxMemoryKiB);
        Assert.Equal(4, SecretSeal.MaxIterations);
        Assert.Equal(4, SecretSeal.MaxParallelism);
    }

    // Sealed with the costs themselves, so the header authenticates: only the bound can refuse the open.
    [Theory]
    [InlineData(256, 4, 1)] // exactly 4 passes
    [InlineData(256, 1, 4)] // exactly 4 lanes
    public void Passphrase_CostsAtTheBounds_AreAccepted(int m, int t, int p)
    {
        var entry = SecretSeal.SealWithPassphrase(Items, Pass, m, t, p);
        Assert.Equal(Items, SecretSeal.OpenWithPassphrase(entry, Pass));
    }

    [Theory]
    [InlineData(256, 5, 1)] // one pass over
    [InlineData(256, 1, 5)] // one lane over
    public void Passphrase_CostsJustOverTheBounds_AreRefusedOnOpen(int m, int t, int p)
    {
        var entry = SecretSeal.SealWithPassphrase(Items, Pass, m, t, p);
        AssertWrongKey(() => SecretSeal.OpenWithPassphrase(entry, Pass));
    }

    // The one slow test: three 256 MiB derivations (two seals, the accepted open); the refused open derives nothing.
    [Fact]
    public void Passphrase_MemoryAtTheBound_IsAccepted_AndOneKiBOver_IsRefused()
    {
        var atCap = SecretSeal.SealWithPassphrase(Items, Pass, 262144, 1, 1);
        Assert.Equal(Items, SecretSeal.OpenWithPassphrase(atCap, Pass));
        var over = SecretSeal.SealWithPassphrase(Items, Pass, 262145, 1, 1);
        AssertWrongKey(() => SecretSeal.OpenWithPassphrase(over, Pass));
    }

    [Theory]
    [InlineData(1048577, 1)] // the old 1 GiB bound and more
    [InlineData(256, 11)]    // the old 10-pass bound and more
    public void Passphrase_CostsFarBeyondTheBounds_AreRefusedOnOpen(int m, int t)
    {
        var entry = Seal();
        var edited = Edit(Edit(entry, "m", _ => m), "t", _ => t);
        AssertWrongKey(() => SecretSeal.OpenWithPassphrase(edited, Pass));
    }

    [Theory]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("12345678901")] // 11 characters
    public void Passphrase_Short_IsRefused(string pass)
    {
        var e = Assert.Throws<BusRefusal>(() => SecretSeal.SealWithPassphrase(Items, pass));
        Assert.Equal("passphrase_too_short", e.Code);
        Assert.Equal("passphrase_too_short", Assert.Throws<BusRefusal>(() => SecretSeal.SealWithPassphrase(Items, null)).Code);
    }

    [Fact]
    public void Passphrase_OfTwelveCharacters_IsAccepted()
    {
        var entry = SecretSeal.SealWithPassphrase(Items, "123456789012", 256, 1, 1);
        Assert.Equal(Items, SecretSeal.OpenWithPassphrase(entry, "123456789012"));
    }

    [Fact]
    public void Passphrase_EmptyList_RoundTrips()
    {
        var entry = SecretSeal.SealWithPassphrase([], Pass, 256, 1, 1);
        Assert.Empty(SecretSeal.OpenWithPassphrase(entry, Pass));
    }

    [Fact]
    public void SealedEntries_HoldNoPlainValue_InUtf8OrUtf16()
    {
        var recipient = SecretSeal.NewRecipient();
        AssertNoPlainValues(Seal());
        AssertNoPlainValues(SecretSeal.SealToRecipient(Items, recipient.PublicKey, MoveId));
        foreach (var i in Items) Assert.DoesNotContain(i.Value, i.ToString());
    }

    [Fact]
    public void Recipient_RoundTrip_AndTheDocumentedHeader()
    {
        var recipient = SecretSeal.NewRecipient();
        var entry = SecretSeal.SealToRecipient(Items, recipient.PublicKey, MoveId);
        var o = JsonNode.Parse(entry)!.AsObject();
        Assert.Equal(["v", "kdf", "epk", "nonce", "ct", "tag"], o.Select(p => p.Key).ToArray());
        Assert.Equal("ecdh-p256-hkdf-sha256", (string)o["kdf"]!);
        Assert.Equal(Items, SecretSeal.OpenFromRecipient(entry, recipient.PrivateKey, MoveId));
        Assert.Equal(Items, SecretSeal.OpenFromRecipient(entry, recipient.PrivateKey, MoveId)); // opening twice is fine
    }

    [Fact]
    public void Recipient_PublicKey_IsABase64SubjectPublicKeyInfoOfAP256Key()
    {
        var r = SecretSeal.NewRecipient();
        using var key = System.Security.Cryptography.ECDiffieHellman.Create();
        key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(r.PublicKey), out _);
        Assert.Equal(256, key.KeySize);
        Assert.NotEqual(r.PublicKey, SecretSeal.NewRecipient().PublicKey);
    }

    [Fact]
    public void Recipient_WrongPrivateKey_WrongMoveId_OrGarbage_IsWrongKey()
    {
        var recipient = SecretSeal.NewRecipient();
        var other = SecretSeal.NewRecipient();
        var entry = SecretSeal.SealToRecipient(Items, recipient.PublicKey, MoveId);
        AssertWrongKey(() => SecretSeal.OpenFromRecipient(entry, other.PrivateKey, MoveId));
        AssertWrongKey(() => SecretSeal.OpenFromRecipient(entry, recipient.PrivateKey, "move-0002"));
        AssertWrongKey(() => SecretSeal.OpenFromRecipient(entry, "not a key", MoveId));
        AssertWrongKey(() => SecretSeal.OpenFromRecipient(entry, other.PublicKey, MoveId));
        AssertWrongKey(() => SecretSeal.OpenFromRecipient(entry, null, MoveId));
    }

    [Theory]
    [InlineData("v")]
    [InlineData("kdf")]
    [InlineData("epk")]
    [InlineData("nonce")]
    [InlineData("ct")]
    [InlineData("tag")]
    public void Recipient_EachFieldChanged_FailsAuthentication(string field)
    {
        var recipient = SecretSeal.NewRecipient();
        var entry = SecretSeal.SealToRecipient(Items, recipient.PublicKey, MoveId);
        var edited = Edit(entry, field, v => v.GetValueKind() == System.Text.Json.JsonValueKind.Number ? (int)v + 1
            : field == "kdf" ? "ecdh-p256" : field == "epk" ? Convert.ToBase64String(Convert.FromBase64String((string)v).Append((byte)0).ToArray()) : Flip((string)v, 0));
        AssertWrongKey(() => SecretSeal.OpenFromRecipient(edited, recipient.PrivateKey, MoveId));
    }

    [Fact]
    public void Recipient_EveryCiphertextByteChanged_FailsAuthentication()
    {
        var recipient = SecretSeal.NewRecipient();
        var entry = SecretSeal.SealToRecipient(Items, recipient.PublicKey, MoveId);
        var length = Convert.FromBase64String((string)JsonNode.Parse(entry)!["ct"]!).Length;
        for (var i = 0; i < length; i++)
        {
            var edited = Edit(entry, "ct", v => Flip((string)v, i));
            AssertWrongKey(() => SecretSeal.OpenFromRecipient(edited, recipient.PrivateKey, MoveId));
        }
    }

    [Fact]
    public void Recipient_SealToAKeyThatIsNotP256_IsRefused()
    {
        using var p384 = System.Security.Cryptography.ECDiffieHellman.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP384);
        var spki = Convert.ToBase64String(p384.ExportSubjectPublicKeyInfo());
        Assert.ThrowsAny<Exception>(() => SecretSeal.SealToRecipient(Items, spki, MoveId));
    }

    [Fact]
    public void AnEntrySealedByPassphrase_IsNotOpenedAsARecipientEntry_AndBackwards()
    {
        var recipient = SecretSeal.NewRecipient();
        AssertWrongKey(() => SecretSeal.OpenFromRecipient(Seal(), recipient.PrivateKey, MoveId));
        AssertWrongKey(() => SecretSeal.OpenWithPassphrase(SecretSeal.SealToRecipient(Items, recipient.PublicKey, MoveId), Pass));
    }
}
