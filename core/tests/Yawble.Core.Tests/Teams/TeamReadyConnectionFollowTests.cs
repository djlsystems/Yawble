using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Connections;
using Yawble.Core.Provenance;
using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Connections;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The "Ready on this computer" entries of a Connection follow it when the person renames or deletes it: through the real ConnectionService and the
/// real TeamReadyChecklist.Read, for the plain entry and for the entry of a secret a move skipped.
/// </summary>
public sealed class TeamReadyConnectionFollowTests : IDisposable
{
    private readonly TempDb _db = new();
    private readonly FailingStore _store = new();
    private readonly ConnectionService _svc;
    private readonly TeamReadyChecklist _list;
    private readonly long _alpha, _beta;

    private sealed class FailingStore : Yawble.Core.Credentials.ICredentialStore, Yawble.Core.Ops.ICredentialIndex
    {
        private readonly MemoryCredentialStore _inner = new();
        public bool FailSet { get; set; }
        public string Kind => "failing";
        public IReadOnlyCollection<string> Keys => _inner.Keys;
        public string? Get(string key) => _inner.Get(key);
        public void Set(string key, string value) => _inner.Set(key, FailSet ? throw new Yawble.Core.Credentials.CredentialStoreException("the store refused") : value);
        public bool Delete(string key) => _inner.Delete(key);
        public bool Has(string key) => _inner.Get(key) is not null;
        public IReadOnlyList<string> KeysWithPrefix(string prefix) => [.. _inner.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal))];
    }

    private static IReadOnlyList<ConnectionField> Fields => [new("sid", "Account SID", false, "ACvalue"), new("token", "Auth token", true, null)];

    public TeamReadyConnectionFollowTests()
    {
        _svc = new ConnectionService(_store, _db.ConnectionString);
        using (var s = _db.OpenStore())
        {
            _alpha = s.CreateTeam("Alpha");
            _beta = s.CreateTeam("Beta");
        }
        _list = new TeamReadyChecklist(_db.ConnectionString)
        {
            Probe = new DependencyProbe(
                connectionExists: (_, name) => _svc.Index().Any(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)),
                connectionState: (_, name, fields) => ConnectionReadiness.Of(_svc, name, fields),
                connectionConfirmed: (_, name) => _svc.Index().FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)) is { } e && _svc.IsConfirmed(e.Id)),
        };
    }

    public void Dispose() => _db.Dispose();

    /// <summary>A Connection with a secret that has no stored value here, made at the window (so confirmed).</summary>
    private long Empty(string name)
    {
        long id;
        using (Actor.Use(Actor.Window)) id = _svc.Save(null, name, Fields, new Dictionary<string, string> { ["token"] = "placeholder-to-clear" }).Id;
        foreach (var key in _store.Keys.Where(k => k.Contains(_svc.StoreKeyOf(id)!, StringComparison.Ordinal)).ToList()) _store.Delete(key);
        return id;
    }

    /// <summary>A Connection with a stored value that was made over the link, so not confirmed at the window.</summary>
    private long Unconfirmed(string name)
    {
        using var _ = Actor.Use(Actor.CloudViewer("viewer"));
        return _svc.Save(null, name, Fields, new Dictionary<string, string> { ["token"] = "old-value-kept-here-1" }).Id;
    }

    private static ReadyItem Plain(string name, params string[] fields) =>
        new(TeamReadyChecklist.Secret, name, "", "", TeamReadyChecklist.ConnectionSubject, fields.Length == 0 ? null : fields);

    private static ReadyItem Skipped(string name, params string[] fields) =>
        new(TeamReadyChecklist.Secret, name, "", "it was moved outside this computer's window", TeamReadyChecklist.ConfirmConnectionSubject, fields.Length == 0 ? null : fields);

    private void Rename(long id, string name)
    {
        using var _ = Actor.Use(Actor.Window);
        _svc.Save(id, name, Fields, new Dictionary<string, string>(), takeOver: true);
    }

    private List<(string Name, string Subject, string Fields)> Names(long team) =>
        [.. _list.Stored(team).Select(i => (i.Name, i.Subject, string.Join(',', i.NamedFields)))];

    [Fact]
    public void Rename_APlainEntryFollowsTheConnection_InEveryTeam_AndTheBoxShowsNoOldName()
    {
        var id = Empty("Twilio account");
        _list.Write(_alpha, [Plain("Twilio account", "token")]);
        _list.Write(_beta, [Plain("twilio ACCOUNT")]);
        Rename(id, "Twilio main");
        foreach (var team in new[] { _alpha, _beta })
        {
            var item = Assert.Single(_list.Read(team));
            Assert.Equal("Twilio main", item.Name);
            Assert.DoesNotContain("Twilio account", item.Fails + item.Fix, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("Twilio main", Assert.Single(_list.Stored(team)).Name);
        }
        Assert.Equal(["token"], _list.Stored(_alpha).Single().NamedFields);
    }

    [Fact]
    public void Rename_ASkippedSecretEntryFollows_AndKeepThisValueStillWorks()
    {
        var id = Unconfirmed("Twilio account");
        _list.Write(_alpha, [Skipped("Twilio account", "token")]);
        using (Actor.Use(Actor.CloudViewer("viewer"))) _svc.Save(id, "Twilio main", Fields, new Dictionary<string, string>());
        var item = Assert.Single(_list.Read(_alpha));
        Assert.Equal((TeamReadyChecklist.ConfirmConnectionSubject, "Twilio main"), (item.Subject, item.Name));
        Assert.DoesNotContain("Twilio account", item.Fails + item.Fix, StringComparison.Ordinal);
        Assert.NotNull(_list.StoredConfirm(_alpha, "Twilio main"));
        Assert.Null(_list.StoredConfirm(_alpha, "Twilio account"));
        Assert.True(_list.RemoveConfirm(_alpha, "Twilio main"));
        Assert.Empty(_list.Stored(_alpha));
    }

    [Fact]
    public void Rename_ThatChangesOnlyTheCase_Works()
    {
        var id = Empty("Twilio account");
        _list.Write(_alpha, [Plain("Twilio account")]);
        Rename(id, "twilio ACCOUNT");
        Assert.Equal("twilio ACCOUNT", Assert.Single(_list.Stored(_alpha)).Name);
        Assert.Equal("twilio ACCOUNT", Assert.Single(_list.Read(_alpha)).Name);
    }

    [Fact]
    public void Rename_LeavesTheEntriesOfOtherNamesAlone()
    {
        var id = Empty("Twilio account");
        _list.Write(_alpha, [Plain("Twilio account"), Plain("Stripe key"), new ReadyItem(TeamReadyChecklist.Secret, "Twilio account", "", "", TeamReadyChecklist.EnvSubject)]);
        Rename(id, "Twilio main");
        Assert.Equal(["Stripe key", "Twilio account", "Twilio main"], _list.Stored(_alpha).Select(i => i.Name).Order(StringComparer.Ordinal));
        Assert.Contains(_list.Stored(_alpha), i => i.Name == "Twilio account" && i.Subject == TeamReadyChecklist.EnvSubject);
    }

    [Fact]
    public void Rename_ToANameThatAlreadyHasAPlainEntry_KeepsOneEntryWithAllNamedFields()
    {
        var id = Empty("Twilio account");
        _list.Write(_alpha, [Plain("Twilio account", "token"), Plain("Twilio main", "sid")]);
        Rename(id, "Twilio main");
        var only = Assert.Single(Names(_alpha));
        Assert.Equal(("Twilio main", TeamReadyChecklist.ConnectionSubject), (only.Name, only.Subject));
        Assert.Equal(["sid", "token"], only.Fields.Split(',').Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Rename_ToANameThatAlreadyHasAnEntry_ASkippedSecretEntryWinsOverAPlainOne(bool skippedIsTheOld)
    {
        var id = Empty("Twilio account");
        _list.Write(_alpha, skippedIsTheOld
            ? [Skipped("Twilio account", "token"), Plain("Twilio main", "sid")]
            : [Plain("Twilio account", "token"), Skipped("Twilio main", "sid")]);
        Rename(id, "Twilio main");
        var only = Assert.Single(Names(_alpha));
        Assert.Equal(("Twilio main", TeamReadyChecklist.ConfirmConnectionSubject), (only.Name, only.Subject));
        Assert.Equal(["sid", "token"], only.Fields.Split(',').Order(StringComparer.Ordinal));
        Assert.Contains("outside this computer's window", Assert.Single(_list.Stored(_alpha)).Fix, StringComparison.Ordinal);
    }

    [Fact]
    public void Rename_ToANameThatHasBothAPlainAndATokenEntry_NeverFailsOnTheKey()
    {
        var id = Empty("Twilio account");
        _list.Write(_alpha, [Plain("Twilio account"), new ReadyItem(TeamReadyChecklist.Secret, "Twilio account", "", "", TeamReadyChecklist.TokenSubject),
            Plain("Twilio main"), new ReadyItem(TeamReadyChecklist.Secret, "twilio MAIN", "", "", TeamReadyChecklist.TokenSubject)]);
        Rename(id, "Twilio main");
        Assert.All(_list.Stored(_alpha), i => Assert.Equal("Twilio main", i.Name, ignoreCase: true));
        Assert.True(_list.Stored(_alpha).Count <= 2);
    }

    [Fact]
    public void Rename_ThatIsRefusedBecauseTheNameIsTaken_ChangesNoEntry()
    {
        var id = Empty("Twilio account");
        Empty("Twilio main");
        _list.Write(_alpha, [Plain("Twilio account", "token")]);
        Assert.Throws<ArgumentException>(() => Rename(id, "Twilio main"));
        Assert.Equal([("Twilio account", TeamReadyChecklist.ConnectionSubject, "token")], Names(_alpha));
    }

    // ------------------------------------------------------------------ delete

    private long Api(long? connection, bool all, params long[] teams)
    {
        using var c = Db.Open(_db.ConnectionString);
        var id = c.ScalarLong("INSERT INTO apis (name, base_url, connection_id, enabled_all, created_at, updated_at) VALUES ($n, 'https://x.example', $c, $a, 't', 't') RETURNING id;",
            ("$n", "api" + Guid.NewGuid().ToString("N")), ("$c", connection), ("$a", all ? 1 : 0));
        foreach (var t in teams) c.Exec("INSERT INTO api_teams (api_id, team_id) VALUES ($i, $t);", ("$i", id), ("$t", t));
        return id;
    }

    private long Mcp(long? connection, bool all, params long[] teams)
    {
        using var c = Db.Open(_db.ConnectionString);
        var id = c.ScalarLong("INSERT INTO mcp_servers (name, command, connection_id, enabled_all, created_at, updated_at) VALUES ($n, 'x', $c, $a, 't', 't') RETURNING id;",
            ("$n", "mcp" + Guid.NewGuid().ToString("N")), ("$c", connection), ("$a", all ? 1 : 0));
        foreach (var t in teams) c.Exec("INSERT INTO mcp_server_teams (server_id, team_id) VALUES ($i, $t);", ("$i", id), ("$t", t));
        return id;
    }

    private long Mailbox(long? connection, bool all, params long[] teams)
    {
        using var c = Db.Open(_db.ConnectionString);
        var id = c.ScalarLong("INSERT INTO email_integrations (name, connection_id, enabled_all, created_at, updated_at) VALUES ($n, $c, $a, 't', 't') RETURNING id;",
            ("$n", "mail" + Guid.NewGuid().ToString("N")), ("$c", connection), ("$a", all ? 1 : 0));
        foreach (var t in teams) c.Exec("INSERT INTO email_integration_teams (email_id, team_id) VALUES ($i, $t);", ("$i", id), ("$t", t));
        return id;
    }

    private long Program(long team, long connection)
    {
        using var c = Db.Open(_db.ConnectionString);
        return c.ScalarLong($$"""
            INSERT INTO host_tasks (team_id, name, repo, program, args, workdir, timeout_s, env_names, watch, pin_mode, command_line_only, env_from_connections, created_at, updated_at, origin, allowed, confirmed, params)
            SELECT {{team}}, 'prog' || abs(random()), 'main', 'dotnet', '[]', '.', 600, '[]', '[]', 'files', 0, '[{"name":"TOK","connectionId":"{{connection}}","field":"token","connectionName":"x"}]', 't', 't', 'person', 1, 1, '[]'
            RETURNING id;
            """);
    }

    private void Remove(long id)
    {
        using var _ = Actor.Use(Actor.Window);
        Assert.True(_svc.Remove(id));
    }

    private void Exec(string sql, params (string, object?)[] args)
    {
        using var c = Db.Open(_db.ConnectionString);
        c.Exec(sql, args);
    }

    [Fact]
    public void Delete_WhenNothingUsesTheConnection_RemovesBothKindsOfEntry_InEveryTeam()
    {
        var id = Empty("Twilio account");
        _list.Write(_alpha, [Plain("Twilio account")]);
        _list.Write(_beta, [Skipped("twilio ACCOUNT", "token")]);
        Remove(id);
        Assert.Empty(_list.Stored(_alpha));
        Assert.Empty(_list.Stored(_beta));
        Assert.Empty(_list.Read(_alpha));
    }

    [Theory]
    [InlineData("api")]
    [InlineData("website")]
    [InlineData("mcp")]
    [InlineData("email")]
    [InlineData("program")]
    public void Delete_WhenSomethingOfTheTeamUsesTheConnection_KeepsTheEntry_AndSaysToAddTheConnection(string user)
    {
        var id = Empty("Twilio account");
        _list.Write(_alpha, [Plain("Twilio account", "token")]);
        _list.Write(_beta, [Skipped("Twilio account", "token")]);
        foreach (var team in new[] { _alpha, _beta })
            _ = user switch
            {
                "api" or "website" => Api(id, false, team),
                "mcp" => Mcp(id, false, team),
                "email" => Mailbox(id, false, team),
                _ => Program(team, id),
            };
        Remove(id);
        foreach (var team in new[] { _alpha, _beta })
        {
            var item = Assert.Single(_list.Read(team));
            Assert.Equal((TeamReadyChecklist.Secret, TeamReadyChecklist.ConnectionSubject, "Twilio account"), (item.Kind, item.Subject, item.Name));
            Assert.Contains("add the Connection Twilio account", item.Fix, StringComparison.Ordinal);
            Assert.Null(item.Link);
            Assert.DoesNotContain("users", item.ToJson().ToJsonString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Delete_AnIntegrationOnForEveryTeam_KeepsTheEntryOfEachTeam()
    {
        var id = Empty("Twilio account");
        _list.Write(_alpha, [Plain("Twilio account")]);
        _list.Write(_beta, [Plain("Twilio account")]);
        Api(id, true);
        Remove(id);
        Assert.Single(_list.Read(_alpha));
        Assert.Single(_list.Read(_beta));
    }

    [Fact]
    public void Delete_WithTwoTeams_OneUsingItAndOneNot_EachGetsItsOwnAnswer()
    {
        var id = Empty("Twilio account");
        _list.Write(_alpha, [Plain("Twilio account")]);
        _list.Write(_beta, [Plain("Twilio account")]);
        Api(id, false, _alpha);
        Mcp(id, false); // on for no team: nobody uses it
        Remove(id);
        Assert.Single(_list.Read(_alpha));
        Assert.Empty(_list.Stored(_beta));
    }

    [Fact]
    public void Delete_AProgramOfAnotherTeam_IsNotAUserOfThisTeam()
    {
        var id = Empty("Twilio account");
        _list.Write(_alpha, [Plain("Twilio account")]);
        Program(_beta, id);
        Remove(id);
        Assert.Empty(_list.Stored(_alpha));
    }

    [Fact]
    public void Delete_ThroughRemoveIf_DecidesTheSameWay_AndARefusedCheckChangesNoEntry()
    {
        var id = Empty("Twilio account");
        _list.Write(_alpha, [Plain("Twilio account")]);
        _list.Write(_beta, [Plain("Twilio account")]);
        Api(id, false, _alpha);
        Assert.False(_svc.RemoveIf(id, _ => false));
        Assert.Single(_list.Stored(_alpha));
        Assert.Single(_list.Stored(_beta));
        Assert.True(_svc.RemoveIf(id, _ => true));
        Assert.Single(_list.Read(_alpha));
        Assert.Empty(_list.Stored(_beta));
    }

    [Fact]
    public void Read_AKeptEntryGoesOnceNoneOfItsRecordedUsersIsLeft()
    {
        var id = Empty("Twilio account");
        _list.Write(_alpha, [Plain("Twilio account")]);
        var api = Api(id, false, _alpha);
        var mcp = Mcp(id, false, _alpha);
        Remove(id);
        Assert.Single(_list.Read(_alpha));
        Exec("DELETE FROM api_teams WHERE api_id = $i;", ("$i", api)); // turned off for the team
        Assert.Single(_list.Read(_alpha));
        var other = Empty("Stripe key");
        Exec("UPDATE mcp_servers SET connection_id = $c WHERE id = $i;", ("$c", other), ("$i", mcp)); // another Connection now
        Assert.Empty(_list.Read(_alpha));
        Assert.Single(_list.Stored(_alpha)); // the read never writes
    }

    [Fact]
    public void Read_AKeptEntryStaysWhileAProgramStillReadsTheDeletedConnection_AndGoesWhenItDoesNot()
    {
        var id = Empty("Twilio account");
        _list.Write(_alpha, [Plain("Twilio account")]);
        var program = Program(_alpha, id);
        Remove(id);
        Assert.Single(_list.Read(_alpha));
        Exec("UPDATE host_tasks SET env_from_connections = '[]' WHERE id = $i;", ("$i", program));
        Assert.Empty(_list.Read(_alpha));
    }

    [Fact]
    public void Read_AnEntryOfAConnectionThatWasNeverHere_HasNoRecordAndStays()
    {
        _list.Write(_alpha, [Plain("Never here", "token")]);
        var item = Assert.Single(_list.Read(_alpha));
        Assert.Contains("add the Connection Never here", item.Fix, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("this is not json")]
    [InlineData("{\"connection\":1,\"users\":[{\"t\":\"api\"}]}")]
    [InlineData("{\"connection\":1,\"users\":[{\"t\":\"unknown\",\"id\":3}]}")]
    [InlineData("{\"users\":[{\"t\":\"api\",\"id\":3}]}")]
    public void Read_AKeptEntryWhoseRecordedUsersCannotBeRead_IsNotChecked_NeverRemoved(string record)
    {
        var id = Empty("Twilio account");
        _list.Write(_alpha, [Plain("Twilio account")]);
        Api(id, false, _alpha);
        Remove(id);
        Exec("UPDATE team_ready_items SET link_entry = $e WHERE team_id = $t;", ("$e", record), ("$t", _alpha));
        var item = Assert.Single(_list.Read(_alpha));
        Assert.Equal("Twilio account", item.Name);
        Assert.Equal(TeamReadyChecklist.Secret, item.Kind);
        Assert.Null(item.Link);
        Assert.True(item.ToJson()["unchecked"]!.GetValue<bool>());
        Assert.Contains("could not be checked", item.Fails, StringComparison.Ordinal);
        Assert.Single(_list.Stored(_alpha));
    }

    [Fact]
    public void Rename_OfAConnectionWithAKeptEntryOfTheNewName_KeepsTheRecordedUsers()
    {
        var gone = Empty("Twilio main");
        _list.Write(_alpha, [Plain("Twilio main")]);
        Api(gone, false, _alpha);
        Remove(gone);
        var id = Empty("Twilio account");
        Rename(id, "Twilio main");
        Assert.Single(_list.Stored(_alpha));
        Assert.Single(_list.Read(_alpha));
    }

    [Fact]
    public void Rename_ThatIsRefusedByTheStore_ChangesNoEntry()
    {
        var id = Empty("Twilio account");
        _list.Write(_alpha, [Plain("Twilio account", "token")]);
        _store.FailSet = true;
        using (Actor.Use(Actor.Window))
            Assert.Throws<Yawble.Core.Credentials.CredentialStoreException>(() =>
                _svc.Save(id, "Twilio main", Fields, new Dictionary<string, string> { ["token"] = "a-new-value-1234" }, takeOver: true));
        Assert.Equal([("Twilio account", TeamReadyChecklist.ConnectionSubject, "token")], Names(_alpha));
        Assert.Equal("Twilio account", _svc.Get(id)!.Name);
    }
}
