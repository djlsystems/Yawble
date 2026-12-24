using Xunit;
using Yawble.Core.Connections;
using Yawble.Core.Credentials;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Teams;

namespace Yawble.Core.Tests.Connections;

/// <summary>Removing a Connection whose credential store throws on one field: the others are still deleted, the failure is logged by names only, the rest of the removal is done.</summary>
public class ConnectionRemoveFailureTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string RefusalText = "refusal-text-of-the-store-7731";
    private const string KeepValue = "value-of-the-first-field-0041";
    private const string FailValue = "value-of-the-failing-field-0042";

    /// <summary>A store that throws when one field's entry is deleted.</summary>
    private sealed class ThrowingStore(string failField) : ICredentialStore
    {
        public readonly MemoryCredentialStore Inner = new();
        public string Kind => "memory";
        public string? Get(string key) => Inner.Get(key);
        public void Set(string key, string value) => Inner.Set(key, value);
        public bool Delete(string key)
        {
            if (key.EndsWith("/" + failField, StringComparison.Ordinal)) throw new CredentialStoreException(RefusalText);
            return Inner.Delete(key);
        }
    }

    private static readonly IReadOnlyList<ConnectionField> Fields = [new("first", "First", true, null), new("second", "Second", true, null), new("third", "Third", true, null)];

    private static Dictionary<string, string> Values() => new() { ["first"] = KeepValue, ["second"] = FailValue, ["third"] = "value-of-the-third-field-0043" };

    private static void AssertLogged(List<string> log)
    {
        var line = Assert.Single(log);
        Assert.Contains("Pair", line);
        Assert.Contains("second", line);
        foreach (var secret in new[] { KeepValue, FailValue, RefusalText }) Assert.DoesNotContain(secret, line);
    }

    [Fact]
    public void Remove_WhenTheStoreThrowsOnOneField_DeletesTheOthers_LogsNames_AndForgetsTheScrubberEntry()
    {
        using var db = new TempDb();
        var store = new ThrowingStore("second");
        var log = new List<string>();
        var service = new ConnectionService(store, db.ConnectionString, log: log.Add);
        var changed = 0;
        service.Changed = () => changed++;
        var id = service.Save(null, "Pair", Fields, Values()).Id;
        var storeKey = service.StoreKeyOf(id)!;
        changed = 0;

        Assert.True(service.Remove(id));

        Assert.Equal(1, changed);
        Assert.Null(service.Get(id));
        Assert.Equal([ConnectionService.Key(storeKey, "second")], store.Inner.Keys.ToArray());
        AssertLogged(log);
        Assert.Equal(KeepValue, SecretScrubber.Scrub(KeepValue));
    }

    [Fact]
    public async Task Rollback_WhenTheStoreThrowsOnOneField_DeletesTheOthers_LogsNames_AndGoesOnToTheNextEntries()
    {
        await using var r = await MoveRig.Start(Ct);
        var store = new ThrowingStore("password");
        var log = new List<string>();
        var connections = new ConnectionService(store, r.TargetDb.ConnectionString, log: log.Add);
        var changed = 0;
        connections.Changed = () => changed++;
        var pair = r.SrcConn("Pair", "secret", MoveRig.FieldsJson(("first", true, null), ("password", true, null)));
        r.SrcApi("PairApi", "https://pair.example.com", pair);
        var after = r.SrcConn("After", "secret", MoveRig.FieldsJson(("token", true, null)));
        r.SrcApi("AfterApi", "https://after.example.com", after);
        var create = new TeamLinkCreate(r.TargetDb.ConnectionString, connections, integrations: r.TargetIntegrations);
        var created = new TeamMoveCreated(r.TargetDb.ConnectionString, connections, cleanup: r.TargetIntegrations);
        create.Apply(r.Request([
            new SecretItem(SecretItem.ConnectionKind, "Pair", "first", KeepValue),
            new SecretItem(SecretItem.ConnectionKind, "Pair", "password", FailValue),
            new SecretItem(SecretItem.ConnectionKind, "After", "token", "value-of-the-next-entry-0044"),
        ]));
        Assert.Equal(3, store.Inner.Keys.Count);
        changed = 0;

        var rollback = created.Rollback(MoveRig.MoveId, r.TargetTeam);

        Assert.Equal(4, rollback.Removed.Count);
        Assert.Contains("After", rollback.Removed);
        Assert.Equal(0, r.TargetCount("SELECT count(*) FROM connections"));
        Assert.Single(store.Inner.Keys);
        Assert.EndsWith("/password", store.Inner.Keys.Single());
        Assert.True(changed >= 1);
        var line = Assert.Single(log);
        Assert.Contains("Pair", line);
        Assert.Contains("password", line);
        foreach (var secret in new[] { KeepValue, FailValue, RefusalText }) Assert.DoesNotContain(secret, line);
        Assert.Equal(KeepValue, SecretScrubber.Scrub(KeepValue));
    }
}
