using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Credentials;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

/// <summary>This computer's move key and its list of compared computers, over a store in memory: never the computer's own.</summary>
public sealed class TeamMoveIdentityTests : IDisposable
{
    private sealed class MemoryStore : ICredentialStore
    {
        public readonly Dictionary<string, string> Entries = new(StringComparer.Ordinal);
        public bool Locked;

        public string Kind { get; set; } = "windows-credential-manager";

        public string? Get(string key) => Locked ? throw new CredentialStoreException("locked") : Entries.GetValueOrDefault(key);

        public void Set(string key, string value)
        {
            if (Locked) throw new CredentialStoreException("locked");
            Entries[key] = value;
        }

        public bool Delete(string key) => Entries.Remove(key);
    }

    private sealed class SettableClock : TimeProvider
    {
        public DateTimeOffset Now = new(2027, 1, 12, 9, 30, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly string _dir = Directory.CreateTempSubdirectory("move-identity-").FullName;
    private readonly MemoryStore _store = new();
    private readonly SettableClock _clock = new();
    private readonly List<string> _log = [];
    private string? _machine = "this-computer";

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private TeamMoveIdentity Make() => new(_store, _dir, _clock, () => _machine, _log.Add);

    private string PeersFile => Path.Combine(_dir, "move-peers.json");
    private string IdentityFile => Path.Combine(_dir, "move-identity.json");

    private static byte[] NewPublicKey()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return key.ExportSubjectPublicKeyInfo();
    }

    private static string Id(TeamMoveKey key) => Convert.ToBase64String(key.PublicKey);

    private static void RefusedWith(string code, Action act) => Assert.Equal(code, Assert.Throws<TeamMoveIdentityException>(act).Code);

    // ---------------------------------------------------------------- the key

    [Fact]
    public void NothingIsMadeOrWritten_BeforeTheFirstUse()
    {
        var identity = Make();
        Assert.False(identity.ComparedBefore);
        Assert.Empty(identity.Peers());
        identity.ForgetAll();
        Assert.Empty(_store.Entries);
        Assert.Empty(Directory.GetFileSystemEntries(_dir));
    }

    [Fact]
    public void TheKeyIsMadeOnce_KeptInTheStore_AndSignsWhatItsPublicKeyVerifies()
    {
        var key = Make().Key();
        var again = Make().Key();

        Assert.Equal(Id(key), Id(again));
        Assert.Equal(["move-identity.key"], _store.Entries.Keys);
        var form = TeamMoveSign.ReceiptForm("m1", key.PublicKey, key.PublicKey, new byte[32]);
        Assert.True(TeamMoveSign.Verify(key.PublicKey, form, again.Sign(form)));

        var file = File.ReadAllText(IdentityFile);
        Assert.DoesNotContain(_store.Entries["move-identity.key"], file);
        Assert.DoesNotContain("this-computer", file);
        var o = JsonNode.Parse(file)!.AsObject();
        Assert.Equal(Id(key), o["publicKey"]!.GetValue<string>());
        Assert.Equal("windows-credential-manager", o["storeKind"]!.GetValue<string>());
        Assert.DoesNotContain(_log, l => l.Contains(Id(key), StringComparison.Ordinal));
    }

    [Fact]
    public void AStoreThatDoesNotAnswer_KeepsEverything_AndRefuses()
    {
        var identity = Make();
        var key = identity.Key();
        identity.Confirm(NewPublicKey(), "Lantern", "c1", "m1");
        var (entry, file, peers) = (_store.Entries["move-identity.key"], File.ReadAllText(IdentityFile), File.ReadAllText(PeersFile));

        _store.Locked = true;
        RefusedWith("move_key_unavailable", () => identity.Key());
        RefusedWith("move_key_unavailable", () => identity.Confirm(NewPublicKey(), "Attic", "c2", "m2"));

        Assert.Equal(entry, _store.Entries["move-identity.key"]);
        Assert.Equal(file, File.ReadAllText(IdentityFile));
        Assert.Equal(peers, File.ReadAllText(PeersFile));
        _store.Locked = false;
        Assert.Equal(Id(key), Id(identity.Key()));
    }

    [Fact]
    public void AStoreOfAnotherKind_KeepsEverything_AndRefuses()
    {
        var identity = Make();
        identity.Key();
        var file = File.ReadAllText(IdentityFile);
        var entry = _store.Entries["move-identity.key"];
        _store.Kind = "file-0600";

        RefusedWith("move_key_unavailable", () => identity.Key());
        _store.Entries.Clear(); // the other store has no key: still none is made
        RefusedWith("move_key_unavailable", () => identity.Key());
        Assert.Empty(_store.Entries);
        Assert.Equal(file, File.ReadAllText(IdentityFile));
        _store.Kind = "windows-credential-manager";
        _store.Entries["move-identity.key"] = entry;
        identity.Key();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not a key")]
    [InlineData("AAAA")]
    public void AnEntryThatIsGoneOrNoKey_GetsANewKey_AndTheListStays(string? stored)
    {
        var identity = Make();
        var old = identity.Key();
        identity.Confirm(NewPublicKey(), "Lantern", "c1", "m1");
        if (stored is null) _store.Entries.Clear();
        else _store.Entries["move-identity.key"] = stored;

        var made = identity.Key();

        Assert.NotEqual(Id(old), Id(made));
        Assert.Single(identity.Peers());
        Assert.Equal(Id(made), JsonNode.Parse(File.ReadAllText(IdentityFile))!["publicKey"]!.GetValue<string>());
    }

    [Fact]
    public void AnotherKeyInTheStore_Wins_AndTheListStays()
    {
        var identity = Make();
        identity.Key();
        identity.Confirm(NewPublicKey(), "Lantern", "c1", "m1");
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        _store.Entries["move-identity.key"] = Convert.ToBase64String(other.ExportPkcs8PrivateKey());

        var key = identity.Key();

        Assert.Equal(Convert.ToBase64String(other.ExportSubjectPublicKeyInfo()), Id(key));
        Assert.Equal(Id(key), JsonNode.Parse(File.ReadAllText(IdentityFile))!["publicKey"]!.GetValue<string>());
        Assert.Single(identity.Peers());
    }

    [Fact]
    public void AnotherComputersDataFolder_GetsANewKeyAndAnEmptyList_ButStillHasCompared()
    {
        var first = Make();
        var old = first.Key();
        var peer = NewPublicKey();
        first.Confirm(peer, "Lantern", "c1", "m1");
        _machine = "another-computer";

        var identity = Make();
        // Before any key is made there, the copied list already counts for nothing.
        Assert.Empty(identity.Peers());
        Assert.Null(identity.Find(peer));
        Assert.True(identity.ComparedBefore);

        Assert.NotEqual(Id(old), Id(identity.Key()));
        Assert.Empty(identity.Peers());
        Assert.True(identity.ComparedBefore);
        identity.Confirm(peer, "Lantern", "c1", "m2");
        Assert.Single(identity.Peers());
    }

    [Fact]
    public void AnotherComputer_WithAStoreThatDoesNotAnswer_RefusesAndChangesNoKey()
    {
        var identity = Make();
        identity.Key();
        var file = File.ReadAllText(IdentityFile);
        _machine = "another-computer";
        _store.Locked = true;

        RefusedWith("move_key_unavailable", () => identity.Key());
        Assert.Equal(file, File.ReadAllText(IdentityFile));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void ASystemIdThatCannotBeRead_KeepsEverything_AndRefuses(string? machine)
    {
        var identity = Make();
        identity.Key();
        identity.Confirm(NewPublicKey(), "Lantern", "c1", "m1");
        var entry = _store.Entries["move-identity.key"];
        _machine = machine;

        RefusedWith("move_key_unavailable", () => identity.Key());
        Assert.Equal(entry, _store.Entries["move-identity.key"]);
        Assert.Single(identity.Peers());
    }

    [Fact]
    public void ThisComputersSystemIdIsRead() => Assert.False(string.IsNullOrWhiteSpace(TeamMoveIdentity.OsMachineId()));

    // ---------------------------------------------------------------- the list

    [Fact]
    public void SameRemembersTheComputer_AndIsReadAgainAfterARestart()
    {
        var peer = NewPublicKey();
        Make().Confirm(peer, "Lantern", "c1", "m1");

        var identity = Make();
        Assert.True(identity.ComparedBefore);
        var kept = Assert.Single(identity.Peers());
        Assert.Equal((TeamMoveSign.Fingerprint(peer), "Lantern", "c1", _clock.Now, "m1", false),
            (kept.Fingerprint, kept.Name, kept.CloudId, kept.ConfirmedAt, kept.ByMove, kept.Used));
        Assert.Equal(peer, kept.PublicKey);
        Assert.Equal(TeamMoveSign.DeviceId(peer), kept.DeviceId);
        Assert.Equal("TeamMovePeer", kept.ToString());
        Assert.Equal(kept.Fingerprint, identity.Find(peer)!.Fingerprint);
        Assert.Null(identity.Find(NewPublicKey()));
    }

    [Fact]
    public void SameOnAKnownKey_KeepsItsMoveDateAndName()
    {
        var identity = Make();
        var peer = NewPublicKey();
        var first = identity.Confirm(peer, "Lantern", "c1", "m1");
        identity.MarkUsed(peer);
        _clock.Now = _clock.Now.AddDays(3);

        identity.Confirm(peer, "Attic", "c2", "m2");

        var kept = Assert.Single(identity.Peers());
        Assert.Equal(("m1", first.ConfirmedAt, "Lantern", "c2", true), (kept.ByMove, kept.ConfirmedAt, kept.Name, kept.CloudId, kept.Used));
        // So Not the same for the second move removes nothing.
        Assert.False(identity.RemoveAddedBy("m2"));
        Assert.Single(identity.Peers());
        Assert.True(identity.RemoveAddedBy("M1"));
        Assert.Empty(identity.Peers());
    }

    [Theory]
    [InlineData("c1", "lantern", 1)] // the same id and name, whatever the case: the old key goes
    [InlineData("c1", "Attic", 2)]
    [InlineData("c2", "Lantern", 2)]
    public void AnOldRecordIsReplaced_OnlyWhenIdAndNameBothMatch_AndOnlyOnceTheNewOneIsUsed(string cloudId, string name, int left)
    {
        var identity = Make();
        var old = NewPublicKey();
        var renewed = NewPublicKey();
        identity.Confirm(old, "Lantern", "c1", "m1");
        identity.Confirm(renewed, name, cloudId, "m2");
        Assert.Equal(2, identity.Peers().Count);

        identity.MarkUsed(renewed);

        Assert.Equal(left, identity.Peers().Count);
        Assert.Equal(left == 2, identity.Find(old) is not null);
        Assert.True(identity.Find(renewed)!.Used);
    }

    [Fact]
    public void ThisComputersOwnKey_IsRefused()
    {
        var identity = Make();
        RefusedWith("same_key", () => identity.Confirm(identity.Key().PublicKey, "Copy", "c1", "m1"));
        Assert.Empty(identity.Peers());
        Assert.False(identity.ComparedBefore);
    }

    [Fact]
    public void A33rdComputerIsRefused_AndNoneIsDropped()
    {
        var identity = Make();
        var keys = Enumerable.Range(0, 32).Select(_ => NewPublicKey()).ToList();
        for (var i = 0; i < keys.Count; i++) identity.Confirm(keys[i], "n" + i, "c" + i, "m" + i);

        RefusedWith("too_many_peers", () => identity.Confirm(NewPublicKey(), "one more", "c99", "m99"));

        Assert.Equal(keys.Select(k => TeamMoveSign.Fingerprint(k)), identity.Peers().Select(p => p.Fingerprint));
        identity.Confirm(keys[5], "n5", "c5", "again"); // a known one is no 33rd
        Assert.True(identity.Forget(TeamMoveSign.Fingerprint(keys[0])));
        identity.Confirm(NewPublicKey(), "one more", "c99", "m99");
        Assert.Equal(32, identity.Peers().Count);
    }

    [Fact]
    public void ForgetAndEmptying_NeverClearThatItHasCompared()
    {
        var identity = Make();
        var (one, two) = (NewPublicKey(), NewPublicKey());
        identity.Confirm(one, "Lantern", "c1", "m1");
        identity.Confirm(two, "Attic", "c2", "m2");

        Assert.True(identity.Forget(TeamMoveSign.Fingerprint(one)));
        Assert.False(identity.Forget(TeamMoveSign.Fingerprint(one)));
        Assert.Single(identity.Peers());
        identity.ForgetAll();
        identity.ForgetAll();

        var again = Make();
        Assert.Empty(again.Peers());
        Assert.True(again.ComparedBefore);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{\"comparedBefore\":false}")]
    [InlineData("{\"comparedBefore\":false,\"peers\":[{}]}")]
    [InlineData("{\"comparedBefore\":false,\"peers\":[{\"publicKey\":\"AAAA\"}]}")]
    public void AListThatCannotBeRead_CountsAsCompared_AndIsSetAside(string content)
    {
        File.WriteAllText(PeersFile, content);
        var identity = Make();

        Assert.True(identity.ComparedBefore);
        Assert.Empty(identity.Peers());

        Assert.Equal(content, File.ReadAllText(PeersFile + ".unreadable"));
        Assert.True(Make().ComparedBefore);
        identity.Confirm(NewPublicKey(), "Lantern", "c1", "m1");
        Assert.Single(identity.Peers());

        // A second damaged list does not take the first copy's place.
        File.WriteAllText(PeersFile, "again");
        Assert.Empty(identity.Peers());
        Assert.Equal(content, File.ReadAllText(PeersFile + ".unreadable"));
        Assert.Equal("again", File.ReadAllText(PeersFile + ".unreadable2"));
    }

    [Fact]
    public void AListTheSystemDoesNotLetBeRead_CountsAsCompared_AndIsNotWrittenOver()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("an open handle keeps another from reading the file on Windows only");
        var identity = Make();
        identity.Confirm(NewPublicKey(), "Lantern", "c1", "m1");
        var before = File.ReadAllText(PeersFile);

        using (new FileStream(PeersFile, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.True(identity.ComparedBefore);
            Assert.Empty(identity.Peers());
            RefusedWith("move_key_unavailable", () => identity.Confirm(NewPublicKey(), "Attic", "c2", "m2"));
            Assert.Throws<IOException>(identity.ForgetAll);
        }

        Assert.Equal(before, File.ReadAllText(PeersFile));
        Assert.False(File.Exists(PeersFile + ".unreadable"));
    }
}
