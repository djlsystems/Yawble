using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Connections;
using Yawble.Core.Ipc;
using Yawble.Core.Policy;
using Yawble.Core.Provenance;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Connections;
using Yawble.Core.Ui;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The Ready list of a team a plain move brought here: every secret the move left unwritten because its Connection is not confirmed at
/// this computer's window has an entry with its reason, also when a value is already here, and it stays on each read. It is done when the
/// Connection is confirmed with a value, or when the person keeps the present value at the window (teams.readyKeepValue, which does not
/// confirm), and it never stops the team. The move's own restore, the real checklist and the real route are used; fakes for the rest.
/// </summary>
public sealed class TeamReadySkippedSecretTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly string Old = string.Concat("old-value-", "kept-here-1");
    private static readonly string Moved = string.Concat("moved-value-", "from-away-2");

    private readonly TempDb _db = new();
    private readonly IndexedStore _store = new();
    private readonly ConnectionService _svc;
    private readonly BusEngine _engine;
    private readonly DependencyProbe _probe;
    private readonly RpcDispatcher _rpc;
    private long _team;
    private string _uid = "";

    /// <summary>A credential store that can say whether a key is stored, as the real ones do (the checklist reads a Connection's value from that).</summary>
    private sealed class IndexedStore : Yawble.Core.Credentials.ICredentialStore, Yawble.Core.Ops.ICredentialIndex
    {
        private readonly MemoryCredentialStore _inner = new();
        public string Kind => "indexed";
        public IReadOnlyCollection<string> Keys => _inner.Keys;
        public string? Get(string key) => _inner.Get(key);
        public void Set(string key, string value) => _inner.Set(key, value);
        public bool Delete(string key) => _inner.Delete(key);
        public bool Has(string key) => _inner.Get(key) is not null;
        public IReadOnlyList<string> KeysWithPrefix(string prefix) => [.. _inner.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal))];
    }

    private static IReadOnlyList<ConnectionField> Fields => [new("sid", "Account SID", false, "ACvalue"), new("token", "Auth token", true, null)];

    public TeamReadySkippedSecretTests()
    {
        _svc = new ConnectionService(_store, _db.ConnectionString);
        _engine = new BusEngine(_db.OpenStore(), new ScriptedRunner(), new BusOptions { IdleOffer = false });
        _probe = new DependencyProbe(
            connectionExists: (_, name) => _svc.Index().Any(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)),
            connectionState: (_, name, fields) => ConnectionReadiness.Of(_svc, name, fields),
            connectionConfirmed: (_, name) => _svc.Index().FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)) is { } e && _svc.IsConfirmed(e.Id));
        _engine.ReadyChecklist.Probe = _probe;
        var terminals = new TerminalHub(new AppEvents());
        var win = OperatingSystem.IsWindows();
        var ui = new UiRpc(_engine, new PolicyStore(_db.ConnectionString),
            new MemberLayouts(win ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data", win ? @"C:\Program Files\Yawble" : "/opt/yawble", win ? @"C:\Users\pat" : "/home/pat"),
            new FakeModelCredentials(), new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, _engine), terminals, 16_384);
        _rpc = new RpcDispatcher(new Yawble.Core.Sandboxing.SandboxPlatformInfo(), () => [], ui: ui, audit: new AuditLog(_db.ConnectionString));
    }

    public ValueTask DisposeAsync()
    {
        _db.Dispose();
        return _engine.DisposeAsync();
    }

    private async Task Team()
    {
        await _engine.CreateTeamAsync("Alpha", ct: Ct);
        var row = (await _engine.TeamKeysForScreenAsync(Ct)).Single();
        (_team, _uid) = (row.TeamId, row.Uid);
    }

    /// <summary>A Connection made over the link (so not confirmed) and holding an old value; <paramref name="value"/> null: no value.</summary>
    private long Planted(string? value = null)
    {
        using var _ = Actor.Use(Actor.CloudViewer("viewer"));
        var id = _svc.Save(null, "Twilio account", Fields, new Dictionary<string, string> { ["token"] = value ?? "placeholder-to-clear" }).Id;
        // No value: the store loses it (the credential store of this computer was cleared).
        if (value is null) foreach (var key in _store.Keys) _store.Delete(key);
        return id;
    }

    /// <summary>The plain move's restore of the carried secret, and the checklist the import writes from what it left to set again.</summary>
    private void Move()
    {
        var secrets = new TeamSecrets(new BusStore(_db.ConnectionString), new TeamEnvVault(_store), _svc, _ => { });
        var restore = secrets.Restore(_team, [new SecretItem(SecretItem.ConnectionKind, "Twilio account", "token", Moved)], "ada", "old", TeamSecrets.ViaMove);
        _engine.ReadyChecklist.Write(_team, TeamReadyChecklist.Items(new TeamNeeds(), _probe, _team, restore.SetAgainItems));
    }

    private void Confirm(long id, IReadOnlyDictionary<string, string>? secrets = null)
    {
        using var _ = Actor.Use(Actor.Window);
        _svc.Save(id, "Twilio account", Fields, secrets ?? new Dictionary<string, string>(), takeOver: true);
    }

    private IReadOnlyList<ReadyItem> Read() => _engine.ReadyChecklist.Read(_team);

    [Fact]
    public async Task ASecretSkippedForAnUnconfirmedConnectionThatHasAValue_HasAnEntryWithItsReason_AndKeepsItOnEachRead()
    {
        await Team();
        var id = Planted(Old);
        Move();
        for (var read = 0; read < 3; read++)
        {
            var item = Assert.Single(Read());
            Assert.Equal((TeamReadyChecklist.Secret, "Twilio account"), (item.Kind, item.Name));
            Assert.Equal(TeamReadyChecklist.ConfirmConnectionSubject, item.Subject);
            Assert.Contains("works with the value that is here, which may be the old one", item.Fails, StringComparison.Ordinal);
            Assert.Contains("outside this computer's window", item.Fix, StringComparison.Ordinal);
            Assert.Contains("Keep this value", item.Fix, StringComparison.Ordinal);
            Assert.True(item.ToJson()["keepable"]!.GetValue<bool>());
        }
        Assert.Equal(Old, _svc.Secrets(id)["token"]);
        Assert.False(_svc.IsConfirmed(id));
    }

    [Fact]
    public async Task ASecretSkippedForAConnectionWithNoValue_SaysWhy_AndOffersNoKeep()
    {
        await Team();
        Planted();
        Move();
        var item = Assert.Single(Read());
        Assert.Contains("outside this computer's window", item.Fix, StringComparison.Ordinal);
        Assert.DoesNotContain("Keep this value", item.Fix, StringComparison.Ordinal);
        Assert.False(item.ToJson().ContainsKey("keepable"));
    }

    [Fact]
    public async Task TheEntry_IsDoneWhenTheConnectionIsConfirmedAtTheWindowAndHasItsValue()
    {
        await Team();
        var id = Planted(Old);
        Move();
        Assert.Single(Read());
        Confirm(id);
        Assert.True(_svc.IsConfirmed(id));
        Assert.Empty(Read());
    }

    [Fact]
    public async Task TheEntry_BecomesThePlainOneForAMissingValue_WhenConfirmedWithNoValue()
    {
        await Team();
        var id = Planted();
        Move();
        Confirm(id);
        var item = Assert.Single(Read());
        Assert.Equal(TeamReadyChecklist.ConnectionSubject, item.Subject);
        Assert.Contains("enter the secret of the Connection Twilio account", item.Fix, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OneEntryForTheConnection_NoPlainEnterTheSecretBesideIt()
    {
        await Team();
        Planted(Old);
        Move();
        // An older plain item of the same Connection, written before, does not show beside the move's entry.
        _engine.ReadyChecklist.Write(_team,
        [
            new ReadyItem(TeamReadyChecklist.Secret, "Twilio account", "calls fail", "enter the secret", TeamReadyChecklist.ConnectionSubject),
            .. TeamReadyChecklist.Items(new TeamNeeds(), _probe, _team, [new SecretToSet(SecretItem.ConnectionKind, "Twilio account", "token") { Why = TeamSecrets.ConfirmReason }]),
        ]);
        var item = Assert.Single(Read());
        Assert.Equal(TeamReadyChecklist.ConfirmConnectionSubject, item.Subject);
    }

    private Task<JsonNode?> Keep(Actor who, string name) =>
        _rpc.DispatchAsAsync(who, "teams.readyKeepValue", new JsonObject { ["teamId"] = _uid, ["name"] = name }, Ct);

    [Fact]
    public async Task KeepValue_AtTheWindow_TakesTheEntryAway_AndDoesNotConfirm()
    {
        await Team();
        var id = Planted(Old);
        Move();
        Assert.Equal("""{"ok":true}""", (await Keep(Actor.Window, "Twilio account"))!.ToJsonString());
        Assert.Empty(Read());
        Assert.Empty(_engine.ReadyChecklist.Stored(_team));
        Assert.False(_svc.IsConfirmed(id));
        Assert.Equal(Old, _svc.Secrets(id)["token"]);
        // A second move still leaves the secret to the person.
        Move();
        Assert.Single(Read());
    }

    [Fact]
    public async Task KeepValue_IsRefusedToEveryViewer_AndTheEntryStays()
    {
        await Team();
        Planted(Old);
        Move();
        foreach (var who in new[] { Actor.CloudViewer("viewer"), Actor.CloudViewer("reader") })
            Assert.Equal("forbidden", (await Assert.ThrowsAsync<RpcException>(() => Keep(who, "Twilio account"))).Code);
        Assert.Single(Read());
    }

    [Fact]
    public async Task KeepValue_IsRefusedWhenNoValueIsHere_AndTheEntryStays()
    {
        await Team();
        Planted();
        Move();
        Assert.Equal("no_value", (await Assert.ThrowsAsync<RpcException>(() => Keep(Actor.Window, "Twilio account"))).Code);
        Assert.Single(Read());
    }

    [Theory]
    [InlineData("io")]
    [InlineData("store")]
    [InlineData("access")]
    public async Task KeepValue_IsRefusedWhileTheStoreFails_AndTheEntryStays(string how)
    {
        await Team();
        Planted(Old);
        Move();
        _engine.ReadyChecklist.Probe = new FakeDependencyProbe { StoreFails = _ => FakeDependencyProbe.StoreFailure(how) };
        var refused = await Assert.ThrowsAsync<RpcException>(() => Keep(Actor.Window, "Twilio account"));
        Assert.Equal("no_value", refused.Code);
        Assert.DoesNotContain(FakeDependencyProbe.StoreFailureText, refused.Message, StringComparison.Ordinal);
        Assert.Single(Read());
    }

    [Fact]
    public async Task KeepValue_ForANameWithNoEntry_IsRefused()
    {
        await Team();
        Planted(Old);
        Assert.Equal("no_such_item", (await Assert.ThrowsAsync<RpcException>(() => Keep(Actor.Window, "Twilio account"))).Code);
    }

    [Fact]
    public async Task TheTeam_ResumesWithTheEntryOpen()
    {
        await Team();
        Planted(Old);
        Move();
        await _engine.PauseTeamAsync("Alpha", Ct);
        await _engine.ResumeTeamAsync("Alpha", Ct);
        Assert.False(_db.OpenStore().Teams().Single(t => t.Id == _team).Paused);
        Assert.Single(Read());
    }
}
