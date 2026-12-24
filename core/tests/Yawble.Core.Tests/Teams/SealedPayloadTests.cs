using System.Text;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

/// <summary>The sealed payload's two forms (the bare list, and the object that binds the hashes of setup.json and manifest.json) and the comparison.</summary>
public class SealedPayloadTests
{
    private const string Pass = "correct horse battery";
    private const string MoveId = "move-0001";

    private static readonly IReadOnlyList<SecretItem> Items =
    [
        new(SecretItem.TeamEnvKind, "DB_PASSWORD", "", "pw-Zx9!distinct-value-1"),
        new(SecretItem.ConnectionKind, "Stripe", "token", "sk_live_distinct_value_2"),
    ];

    private static readonly byte[] Setup = Encoding.UTF8.GetBytes("{\"entries\":[]}");
    private static readonly byte[] Manifest = Encoding.UTF8.GetBytes("{\"format\":\"yawble-team-export\"}");

    private static SealHashes Hashes => SealHashes.Of(Setup, Manifest);

    private static string SealPass(SealHashes? hashes) => SecretSeal.SealWithPassphrase(Items, Pass, 256, 1, 1, hashes);

    [Fact]
    public void Passphrase_ObjectForm_RoundTrips_AndTheOldReaderStillGetsTheItems()
    {
        var entry = SealPass(Hashes);
        var payload = SecretSeal.OpenPayloadWithPassphrase(entry, Pass);
        Assert.Equal(Items, payload.Items);
        Assert.Equal(Hashes, payload.Hashes);
        Assert.Equal(Items, SecretSeal.OpenWithPassphrase(entry, Pass));
    }

    [Fact]
    public void Passphrase_BareList_HasNoHashes_AndIsWhatAnExportWritesWithoutBinding()
    {
        var payload = SecretSeal.OpenPayloadWithPassphrase(SealPass(null), Pass);
        Assert.Equal(Items, payload.Items);
        Assert.Null(payload.Hashes);
        Assert.Equal(HashCheck.HashMissing, SecretSeal.CompareHashes(payload, Setup, Manifest));
    }

    [Fact]
    public void Recipient_BothForms_RoundTrip()
    {
        var key = SecretSeal.NewRecipient();
        var bound = SecretSeal.SealToRecipient(Items, key.PublicKey, MoveId, Hashes);
        var bare = SecretSeal.SealToRecipient(Items, key.PublicKey, MoveId);
        var a = SecretSeal.OpenPayloadFromRecipient(bound, key.PrivateKey, MoveId);
        var b = SecretSeal.OpenPayloadFromRecipient(bare, key.PrivateKey, MoveId);
        Assert.Equal(Items, a.Items);
        Assert.Equal(Hashes, a.Hashes);
        Assert.Equal(Items, b.Items);
        Assert.Null(b.Hashes);
        Assert.Equal(Items, SecretSeal.OpenFromRecipient(bound, key.PrivateKey, MoveId));
    }

    [Fact]
    public void Compare_EqualDifferentAndMissing()
    {
        var bound = SecretSeal.OpenPayloadWithPassphrase(SealPass(Hashes), Pass);
        Assert.Equal(HashCheck.Equal, SecretSeal.CompareHashes(bound, Setup, Manifest));

        var setup = (byte[])Setup.Clone();
        setup[3] ^= 0x01;
        Assert.Equal(HashCheck.Different, SecretSeal.CompareHashes(bound, setup, Manifest));

        var manifest = (byte[])Manifest.Clone();
        manifest[^2] ^= 0x01;
        Assert.Equal(HashCheck.Different, SecretSeal.CompareHashes(bound, Setup, manifest));

        // A byte added at the end, and an entry that is not there, are changes too.
        Assert.Equal(HashCheck.Different, SecretSeal.CompareHashes(bound, [.. Setup, (byte)' '], Manifest));
        Assert.Equal(HashCheck.Different, SecretSeal.CompareHashes(bound, null, Manifest));
        Assert.Equal(HashCheck.Different, SecretSeal.CompareHashes(bound, Setup, null));

        Assert.Equal(HashCheck.HashMissing, SecretSeal.CompareHashes(new SealedPayload(Items, null), Setup, Manifest));
        Assert.Equal(HashCheck.HashMissing, SecretSeal.CompareHashes(new SealedPayload(Items, null), null, null));
    }

    [Fact]
    public void Hash_IsLowercaseHexOfTheExactBytes()
    {
        var h = SecretSeal.Sha256Hex(Encoding.UTF8.GetBytes("abc"));
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", h);
        Assert.Equal(SecretSeal.Sha256Hex(Setup), Hashes.SetupSha256);
        Assert.NotEqual(Hashes.SetupSha256, Hashes.ManifestSha256);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ABCDEF")]
    [InlineData("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015AD")]
    [InlineData("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015a")]
    public void ABadHash_IsNotSealed(string bad)
    {
        Assert.Throws<ArgumentException>(() => SecretSeal.SealWithPassphrase(Items, Pass, 256, 1, 1, new SealHashes(bad, Hashes.ManifestSha256)));
        Assert.Throws<ArgumentException>(() => SecretSeal.SealWithPassphrase(Items, Pass, 256, 1, 1, new SealHashes(Hashes.SetupSha256, bad)));
    }

    [Fact]
    public void ChangedEntry_StillFailsAsWrongKey_ForTheObjectForm()
    {
        var entry = SealPass(Hashes);
        var o = System.Text.Json.Nodes.JsonNode.Parse(entry)!.AsObject();
        var ct = Convert.FromBase64String((string)o["ct"]!);
        ct[0] ^= 0x01;
        o["ct"] = Convert.ToBase64String(ct);
        var e = Assert.Throws<BusRefusal>(() => SecretSeal.OpenPayloadWithPassphrase(o.ToJsonString(), Pass));
        Assert.Equal(SecretSeal.WrongKeyCode, e.Code);
    }

    [Fact]
    public void ExportSecrets_BindsHashes_IsOffByDefault_AndSealsEachForm()
    {
        Assert.False(new ExportSecrets(Pass).BindsHashes);
        var bound = new ExportSecrets(Pass) { BindsHashes = true };
        Assert.True(bound.BindsHashes);
        Assert.DoesNotContain(Pass, bound.ToString());

        var open = new ImportSecrets(Pass);
        var withHashes = open.OpenPayload(bound.Seal(Items, Hashes));
        Assert.Equal(Hashes, withHashes.Hashes);
        Assert.Equal(Items, open.Open(bound.Seal(Items, Hashes)));
        Assert.Null(open.OpenPayload(new ExportSecrets(Pass).Seal(Items)).Hashes);
    }

    [Fact]
    public void ThePayloadAndItsText_NeverPrintAValue()
    {
        var payload = SecretSeal.OpenPayloadWithPassphrase(SealPass(Hashes), Pass);
        Assert.DoesNotContain("pw-Zx9", payload.ToString());
        Assert.DoesNotContain("sk_live", payload.ToString());
    }
}
