using System.Security.Cryptography;
using Xunit;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

/// <summary>What the two computers of a move hash and sign, and how strictly a value from the other one is read.</summary>
public class TeamMoveSignTests
{
    private const string MoveId = "move-0001";
    private static readonly Guid TeamUid = Guid.Parse("00112233-4455-6677-8899-AABBCCDDEEFF");

    private static byte[] Fill(byte value, int length) => Enumerable.Repeat(value, length).ToArray();

    // Fixed bytes: a form asks for the length of a field, not for a key that exists. The expected hashes were worked out from
    // the written form (label, then length and bytes per field), not with the code under test.
    private static readonly byte[] SourceKey = Fill(1, 91);
    private static readonly byte[] TargetKey = Fill(2, 91);
    private static readonly byte[] SourceRandom = Fill(3, 32);
    private static readonly byte[] Challenge = Fill(4, 32);
    private static readonly byte[] PackageHash = Fill(5, 32);
    private static readonly byte[] OneTimeKey = Fill(6, 91);

    private static string Hex(byte[] bytes) => Convert.ToHexStringLower(bytes);

    private static string Hash(byte[] form) => Hex(SHA256.HashData(form));

    [Fact]
    public void Commit_HasAKnownAnswer() =>
        Assert.Equal("0660d580f9d38ef67943b72a5d61d9cbf3aca275af3f5c75a157b6e9ea1f3bfd",
            Hex(TeamMoveSign.Commit(MoveId, SourceKey, SourceRandom)));

    [Fact]
    public void PairCode_HasAKnownAnswer()
    {
        Assert.Equal("a64afc6dfebe5a35eb3a481f84e6563f71be0b803cce69436450136629e52e39",
            Hash(TeamMoveSign.PairForm(MoveId, SourceKey, SourceRandom, TargetKey, Challenge)));
        Assert.Equal("UZFPY3P6XZNDL2Z2JAPY", TeamMoveSign.PairCode(MoveId, SourceKey, SourceRandom, TargetKey, Challenge));
    }

    [Fact]
    public void PackageSignature_HasAKnownAnswer() =>
        Assert.Equal("f35e64fa024937499b81696c19c485715ef3c3619e1017249a92823db6ca7ec3",
            Hash(TeamMoveSign.PackageForm(MoveId, true, TeamUid, SourceKey, TargetKey, Challenge, PackageHash)));

    [Fact]
    public void SecretsKeySignature_HasAKnownAnswer() =>
        Assert.Equal("3d67349f6ca71527cf3a9d60d0b4e321d04de687b6304a797d4450f1452a4a13",
            Hash(TeamMoveSign.SecretsKeyForm(MoveId, true, TeamUid, SourceKey, TargetKey, Challenge, OneTimeKey)));

    [Fact]
    public void Receipt_HasAKnownAnswer() =>
        Assert.Equal("bf2574b421e222d72a498ea6adc21caf1ac1b7528d90705d797be27cb1236543",
            Hash(TeamMoveSign.ReceiptForm(MoveId, SourceKey, TargetKey, PackageHash)));

    [Fact]
    public void AComputersFingerprintAndId_HaveAKnownAnswer()
    {
        Assert.Equal("614e82506390a4208d4ca6b669f24f04b681d67c646e7010c06f0cfa764ab3e0", TeamMoveSign.Fingerprint(SourceKey));
        Assert.Equal("MFHIEUDDSC", TeamMoveSign.DeviceId(SourceKey));
    }

    [Fact]
    public void AFieldOfAnotherLength_IsNeverHashed()
    {
        Assert.Throws<ArgumentException>(() => TeamMoveSign.Commit(MoveId, Fill(1, 90), SourceRandom));
        Assert.Throws<ArgumentException>(() => TeamMoveSign.Commit(MoveId, SourceKey, Fill(3, 31)));
        Assert.Throws<ArgumentException>(() => TeamMoveSign.PairCode(MoveId, SourceKey, SourceRandom, Fill(2, 92), Challenge));
        Assert.Throws<ArgumentException>(() => TeamMoveSign.PairCode(MoveId, SourceKey, SourceRandom, TargetKey, Fill(4, 33)));
        Assert.Throws<ArgumentException>(() => TeamMoveSign.PackageForm(MoveId, true, TeamUid, SourceKey, TargetKey, Challenge, []));
        Assert.Throws<ArgumentException>(() => TeamMoveSign.SecretsKeyForm(MoveId, true, TeamUid, SourceKey, TargetKey, Challenge, []));
        Assert.Throws<ArgumentException>(() => TeamMoveSign.ReceiptForm("", SourceKey, TargetKey, PackageHash));
        Assert.Throws<ArgumentException>(() => TeamMoveSign.Fingerprint(Fill(1, 32)));
    }

    // ---------------------------------------------------------------- reading

    private static byte[] NewKey(ECCurve curve)
    {
        using var key = ECDsa.Create(curve);
        return key.ExportSubjectPublicKeyInfo();
    }

    [Fact]
    public void APublicKey_IsReadOnlyInItsOneForm()
    {
        var key = NewKey(ECCurve.NamedCurves.nistP256);
        var text = Convert.ToBase64String(key);
        Assert.Equal(124, text.Length);
        Assert.Equal(key, TeamMoveSign.PublicKey(text));

        var offCurve = (byte[])key.Clone();
        offCurve[^1] ^= 1;
        var otherHead = (byte[])key.Clone();
        otherHead[22] ^= 1; // another curve's id
        foreach (var bad in new string?[]
                 {
                     null, "", "!" + text[1..], text[..120], text + "AAAA", " " + text[1..],
                     Convert.ToBase64String(key[..90]), Convert.ToBase64String([.. key, 0]),
                     Convert.ToBase64String(offCurve), Convert.ToBase64String(otherHead),
                     Convert.ToBase64String(NewKey(ECCurve.NamedCurves.nistP384)),
                 })
            Assert.Null(TeamMoveSign.PublicKey(bad));
    }

    [Theory]
    [InlineData(32, 44)]
    [InlineData(64, 88)]
    public void ARandomValueAndASignature_HaveExactLengths(int bytes, int characters)
    {
        Func<string?, byte[]?> read = bytes == 32 ? TeamMoveSign.Random : TeamMoveSign.Signature;
        var value = RandomNumberGenerator.GetBytes(bytes);
        var text = Convert.ToBase64String(value);
        Assert.Equal(characters, text.Length);
        Assert.Equal(value, read(text));

        var zero = Convert.ToBase64String(new byte[bytes]);
        var strayBit = zero.TrimEnd('=')[..^1] + "B" + new string('=', zero.Length - zero.TrimEnd('=').Length);
        foreach (var bad in new string?[]
                 {
                     null, "", text[..^1], text + "=", "?" + text[1..], " " + text[1..], strayBit,
                     Convert.ToBase64String(new byte[bytes - 1]), Convert.ToBase64String(new byte[bytes + 1]),
                 })
            Assert.Null(read(bad));
    }

    [Theory]
    [InlineData("a", true)]
    [InlineData("Abc_123-x", true)]
    [InlineData("", false)]
    [InlineData("a b", false)]
    [InlineData("a\n", false)]
    [InlineData("a/b", false)]
    [InlineData("é", false)]
    public void AComputersCloudId_IsPlainText(string id, bool ok) => Assert.Equal(ok, TeamMoveSign.IsComputerId(id));

    [Fact]
    public void AComputersCloudId_IsAtMost64Characters()
    {
        Assert.True(TeamMoveSign.IsComputerId(new string('a', 64)));
        Assert.False(TeamMoveSign.IsComputerId(new string('a', 65)));
        Assert.False(TeamMoveSign.IsComputerId(null));
    }

    // ---------------------------------------------------------------- signatures

    private static void RefusesEveryFlippedByte(ECDsa signer, byte[] form)
    {
        var publicKey = signer.ExportSubjectPublicKeyInfo();
        var signature = signer.SignData(form, HashAlgorithmName.SHA256);
        Assert.Equal(64, signature.Length);
        Assert.True(TeamMoveSign.Verify(publicKey, form, signature));
        // Every byte of every field, the label and the lengths included.
        for (var i = 0; i < form.Length; i++)
        {
            form[i] ^= 1;
            Assert.False(TeamMoveSign.Verify(publicKey, form, signature));
            form[i] ^= 1;
        }
        signature[0] ^= 1;
        Assert.False(TeamMoveSign.Verify(publicKey, form, signature));
        signature[0] ^= 1;
        Assert.False(TeamMoveSign.Verify(publicKey, form, signature.AsSpan(1)));
        Assert.False(TeamMoveSign.Verify(NewKey(ECCurve.NamedCurves.nistP256), form, signature));
        Assert.False(TeamMoveSign.Verify(SourceKey, form, signature));
    }

    [Fact]
    public void ASignedForm_FailsWithAnyByteChanged()
    {
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        RefusesEveryFlippedByte(signer, TeamMoveSign.PackageForm(MoveId, false, TeamUid, SourceKey, TargetKey, Challenge, PackageHash));
        RefusesEveryFlippedByte(signer, TeamMoveSign.SecretsKeyForm(MoveId, true, TeamUid, SourceKey, TargetKey, Challenge, OneTimeKey));
        RefusesEveryFlippedByte(signer, TeamMoveSign.ReceiptForm(MoveId, SourceKey, TargetKey, PackageHash));
    }

    [Fact]
    public void EveryFieldOfTheCommitAndThePairCode_ChangesTheResult()
    {
        var other = Fill(9, 91);
        var random = Fill(9, 32);
        var commit = Hex(TeamMoveSign.Commit(MoveId, SourceKey, SourceRandom));
        Assert.All(new[]
        {
            TeamMoveSign.Commit("move-0002", SourceKey, SourceRandom), TeamMoveSign.Commit(MoveId, other, SourceRandom),
            TeamMoveSign.Commit(MoveId, SourceKey, random),
        }, changed => Assert.NotEqual(commit, Hex(changed)));

        var code = TeamMoveSign.PairCode(MoveId, SourceKey, SourceRandom, TargetKey, Challenge);
        Assert.All(new[]
        {
            TeamMoveSign.PairCode("move-0002", SourceKey, SourceRandom, TargetKey, Challenge),
            TeamMoveSign.PairCode(MoveId, other, SourceRandom, TargetKey, Challenge),
            TeamMoveSign.PairCode(MoveId, SourceKey, random, TargetKey, Challenge),
            TeamMoveSign.PairCode(MoveId, SourceKey, SourceRandom, other, Challenge),
            TeamMoveSign.PairCode(MoveId, SourceKey, SourceRandom, TargetKey, random),
        }, changed => Assert.NotEqual(code, changed));
    }
}
