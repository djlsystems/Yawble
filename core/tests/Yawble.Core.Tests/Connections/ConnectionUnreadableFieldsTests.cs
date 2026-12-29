using Xunit;
using Yawble.Core.Connections;
using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;

namespace Yawble.Core.Tests.Connections;

/// <summary>
/// A Connection whose stored fields cannot be read is listed as needing a reconnect by every reader at once, whether the fields broke after the
/// service started or before, and no secret is read to say so.
/// </summary>
public sealed class ConnectionUnreadableFieldsTests : IDisposable
{
    private readonly TempDb _db = new();
    private readonly CountingStore _store = new();

    private sealed class CountingStore : Yawble.Core.Credentials.ICredentialStore, Yawble.Core.Ops.ICredentialIndex
    {
        private readonly MemoryCredentialStore _inner = new();
        public int Gets { get; private set; }
        public string Kind => "counting";
        public IReadOnlyCollection<string> Keys => _inner.Keys;
        public string? Get(string key)
        {
            Gets++;
            return _inner.Get(key);
        }
        public void Set(string key, string value) => _inner.Set(key, value);
        public bool Delete(string key) => _inner.Delete(key);
        public bool Has(string key) => _inner.Keys.Contains(key);
        public IReadOnlyList<string> KeysWithPrefix(string prefix) => [.. _inner.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal))];
    }

    public void Dispose() => _db.Dispose();

    private static IReadOnlyList<ConnectionField> Token => [new("token", "API key", true, null)];

    private long Works(ConnectionService svc, string name = "Billing key", string kind = "secret")
    {
        var id = kind == "website"
            ? svc.Save(null, name, [new ConnectionField("site", "Site", false, "https://x.example/")], new Dictionary<string, string>(), "website").Id
            : svc.Save(null, name, Token, new Dictionary<string, string> { ["token"] = "a-secret-value-12345" }).Id;
        svc.MarkStatus(id, "works", "ok");
        return id;
    }

    private void Damage(long id, string fields)
    {
        using var c = Db.Open(_db.ConnectionString);
        c.Exec("UPDATE connections SET fields = $f WHERE id = $i;", ("$f", fields), ("$i", id));
    }

    private static void AssertListed(ConnectionService svc, long id)
    {
        Assert.Contains(svc.NeedingReconnect(), b => b.Id == id && b.Status == "needs_reconnect" && b.StatusReason is { Length: > 0 });
        var brief = svc.Brief(id)!;
        Assert.Equal("needs_reconnect", brief.Status);
        Assert.NotNull(brief.StatusReason);
        Assert.Equal("needs_reconnect", svc.Index().Single(e => e.Id == id).Status);
        Assert.Equal("needs_reconnect", svc.List().Single(v => v.Id == id).Status);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[{\"key\":\"token\"}]")]
    [InlineData("{}")]
    public void FieldsThatBreakAfterTheServiceStarted_AreListedAtOnce_ByEveryReader(string damaged)
    {
        var svc = new ConnectionService(_store, _db.ConnectionString);
        var id = Works(svc);
        var other = Works(svc, "Fine key");
        Assert.Empty(svc.NeedingReconnect());
        Damage(id, damaged);
        AssertListed(svc, id);
        Assert.DoesNotContain(svc.NeedingReconnect(), b => b.Id == other);
        Assert.Equal("works", svc.Brief(other)!.Status);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[{\"key\":\"token\"}]")]
    public void FieldsThatWereBrokenBeforeTheServiceStarted_AreListedByEveryReader(string damaged)
    {
        var id = Works(new ConnectionService(_store, _db.ConnectionString));
        Damage(id, damaged);
        AssertListed(new ConnectionService(_store, _db.ConnectionString, log: _ => { }), id);
    }

    [Fact]
    public void NoSecretIsReadToSayIt()
    {
        var svc = new ConnectionService(_store, _db.ConnectionString);
        var id = Works(svc);
        Damage(id, "not json");
        var before = _store.Gets;
        _ = svc.NeedingReconnect();
        _ = svc.Brief(id);
        _ = svc.Index();
        Assert.Equal(before, _store.Gets);
    }

    [Fact]
    public void SavingTheConnectionAgain_TakesItOffTheList()
    {
        var svc = new ConnectionService(_store, _db.ConnectionString);
        var id = Works(svc);
        Damage(id, "not json");
        AssertListed(svc, id);
        svc.Save(id, "Billing key", Token, new Dictionary<string, string> { ["token"] = "another-secret-value-1" });
        Assert.Empty(svc.NeedingReconnect());
        Assert.NotEqual("needs_reconnect", svc.Brief(id)!.Status);
    }

    [Theory]
    [InlineData("secret", ConnectionState.NotWorking)]
    [InlineData("website", ConnectionState.SignedOut)]
    public void TheReadyBoxReadsAnUnreadableConnectionAsNotWorking_AtOnce(string kind, ConnectionState expected)
    {
        var svc = new ConnectionService(_store, _db.ConnectionString);
        var id = Works(svc, kind: kind);
        Assert.Equal(ConnectionState.Ready, ConnectionReadiness.Of(svc, "Billing key", []));
        Damage(id, "not json");
        Assert.Equal(expected, ConnectionReadiness.Of(svc, "Billing key", []));
    }
}
