using System.Security.Cryptography;
using System.Text;
using Xunit;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

/// <summary>The codes compared in a team move: the fixed form that is hashed, and the 20 characters made of it.</summary>
public class TeamMoveCheckTests
{
    private const string MoveId = "move0123456789abcdef0123456789ab";
    private static readonly byte[] Key = [.. Enumerable.Range(0, 91).Select(i => (byte)i)];
    private static readonly byte[] PackageHash = [.. Enumerable.Range(100, 32).Select(i => (byte)i)];

    // Both codes were worked out outside this code (label, 4-byte lengths, SHA-256, the first 100 bits in Base32).
    [Fact]
    public void FixedBytes_GiveTheExpectedCodes()
    {
        Assert.Equal("UNRUBVZTZCV3FR5OY7XM", TeamMoveCheck.KeyCode(MoveId, Key, true));
        Assert.Equal("YPEI4UZM45EHZGZD24XS", TeamMoveCheck.KeyCode(MoveId, Key, false));
        Assert.Equal("FYNCBR6HKHM3LIGTSWLU", TeamMoveCheck.PackageCode(MoveId, Key, PackageHash));
    }

    [Fact]
    public void AnotherPackageKeyOrMove_GivesAnotherPackageCode_AndAPackageCodeNeedsAHash()
    {
        byte[] otherPackage = [.. PackageHash], otherKey = [.. Key];
        otherPackage[31] ^= 1;
        otherKey[0] ^= 1;
        var codes = new[]
        {
            TeamMoveCheck.PackageCode(MoveId, Key, PackageHash), TeamMoveCheck.PackageCode(MoveId, Key, otherPackage), TeamMoveCheck.PackageCode(MoveId, otherKey, PackageHash),
            TeamMoveCheck.PackageCode(MoveId, [], PackageHash), TeamMoveCheck.PackageCode("other0123456789", Key, PackageHash),
        };
        Assert.Equal(codes.Length, codes.Distinct().Count());
        Assert.Throws<ArgumentException>(() => TeamMoveCheck.PackageCode(MoveId, Key, []));
    }

    [Theory]
    [InlineData("\"FYNCBR6HKHM3LIGTSWLU\"", "FYNCBR6HKHM3LIGTSWLU")]
    [InlineData("null", null)]
    [InlineData("7", null)]
    [InlineData("\"\"", null)]
    [InlineData("\"FYNCBR6HKHM3LIGTSWL\"", null)]
    [InlineData("\"FYNCBR6HKHM3LIGTSWL1\"", null)]
    public void ACodeInARecord_IsReadWhenItIsOne_AndIsNoneOtherwise(string stored, string? code) =>
        Assert.Equal(code, TeamMoveCheck.CodeOf(System.Text.Json.Nodes.JsonNode.Parse(stored)));

    [Fact]
    public void TheForm_IsTheLabel_ThenEachFieldAfterItsLength_AndThePackageHashLast()
    {
        byte[] head = [.. Encoding.UTF8.GetBytes("yawble-move-key/2"), 0, 0, 0, 32, .. Encoding.UTF8.GetBytes(MoveId), 0, 0, 0, 91, .. Key, 0, 0, 0, 7, .. "creates"u8];
        Assert.Equal(head, TeamMoveCheck.Form(TeamMoveCheck.KeyLabel, MoveId, Key, default, TeamMoveCheck.KindCreates));
        byte[] plainHead = [.. Encoding.UTF8.GetBytes("yawble-move-key/2"), 0, 0, 0, 32, .. Encoding.UTF8.GetBytes(MoveId), 0, 0, 0, 91, .. Key, 0, 0, 0, 5, .. "plain"u8];
        Assert.Equal(plainHead, TeamMoveCheck.Form(TeamMoveCheck.KeyLabel, MoveId, Key, default, TeamMoveCheck.KindPlain));
        // A move without secrets has no key: its length is still there, as 0.
        byte[] package = [.. Encoding.UTF8.GetBytes("yawble-move-check/1"), 0, 0, 0, 32, .. Encoding.UTF8.GetBytes(MoveId), 0, 0, 0, 0, .. PackageHash];
        Assert.Equal(package, TeamMoveCheck.Form(TeamMoveCheck.PackageLabel, MoveId, [], PackageHash));
        Assert.Throws<ArgumentException>(() => TeamMoveCheck.Form(TeamMoveCheck.PackageLabel, MoveId, Key, PackageHash.AsSpan(1)));
    }

    [Fact]
    public void AByteMovedFromTheMoveIdToTheKey_AnotherIdKeyOrLabel_GivesAnotherCode()
    {
        var codes = new[]
        {
            TeamMoveCheck.KeyCode("abcdefgh", "ijk"u8, true), TeamMoveCheck.KeyCode("abcdefghi", "jk"u8, true), TeamMoveCheck.KeyCode("Abcdefgh", "ijk"u8, true),
            TeamMoveCheck.KeyCode("abcdefgh", "ijl"u8, true), TeamMoveCheck.KeyCode("abcdefgh", "ijk"u8, false), TeamMoveCheck.Code(TeamMoveCheck.PackageLabel, "abcdefgh", "ijk"u8),
        };
        Assert.Equal(codes.Length, codes.Distinct().Count());
        Assert.All(codes, c => Assert.Matches("^[A-Z2-7]{20}$", c));
    }

    [Fact]
    public void TheKindOfTheMove_IsPartOfTheKeyCode_AndTheKeyLabelIsVersion2()
    {
        Assert.Equal("yawble-move-key/2", TeamMoveCheck.KeyLabel);
        Assert.NotEqual(TeamMoveCheck.KeyCode(MoveId, Key, true), TeamMoveCheck.KeyCode(MoveId, Key, false));
        Assert.Equal("creates", TeamMoveCheck.KindOf(true));
        Assert.Equal("plain", TeamMoveCheck.KindOf(false));
    }

    [Fact]
    public void AKey_IsAP256PublicKeyOfTheFixedSize_AndNothingElse()
    {
        var key = SecretSeal.NewRecipient().PublicKey;
        Assert.Equal(TeamMoveCheck.KeyBytes, TeamMoveCheck.KeyOf(key)!.Length);
        Assert.Null(TeamMoveCheck.KeyOf(null));
        Assert.Null(TeamMoveCheck.KeyOf(""));
        Assert.Null(TeamMoveCheck.KeyOf("not a key"));
        Assert.Null(TeamMoveCheck.KeyOf(Convert.ToBase64String(Key)));
        // The same key with a byte after it is not of the fixed size.
        Assert.Null(TeamMoveCheck.KeyOf(Convert.ToBase64String([.. Convert.FromBase64String(key), 0])));
        using var p384 = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP384);
        Assert.Null(TeamMoveCheck.KeyOf(Convert.ToBase64String(p384.ExportSubjectPublicKeyInfo())));
    }

    [Theory]
    [InlineData("  Birch ", "Birch")]
    [InlineData(null, "other")]
    [InlineData("   ", "other")]
    [InlineData("Bir\u202Ech", "other")]
    [InlineData("Birch\nSame", "other")]
    public void ANameFromTheCloud_IsShownTrimmed_OrNotAtAllWhenItHidesSomething(string? name, string shown) =>
        Assert.Equal(shown, TeamMoveCheck.DisplayName(name, "other"));

    [Fact]
    public void ALongName_IsCut() => Assert.Equal(100, TeamMoveCheck.DisplayName(new string('n', 500), "other").Length);
}
