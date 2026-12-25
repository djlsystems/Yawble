using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Connections;
using Yawble.Core.Storage;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// What a move made and how it is taken back: the record, the fingerprint (the columns of the design's table, open fields by name only) and the
/// rollback, called directly, with a stop at each point between a row and its secret, and with another team using an entry.
/// </summary>
public class TeamMoveCreatedTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string Sid = "A" + "C" + string.Concat(Enumerable.Repeat("2b", 16));
    private const string TokenValue = "twilio-auth-value-0011";

    private sealed class StopHere(string at) : Exception(at);

    private static async Task<MoveRig> Package(CancellationToken ct)
    {
        var r = await MoveRig.Start(ct);
        var twilio = r.SrcConn("Twilio", "secret", MoveRig.FieldsJson(("sid", false, Sid), ("region", false, "us"), ("token", true, null)));
        var api = r.SrcApi("Twilio", "https://api.twilio.com", twilio);
        r.SrcAction(api, "GET /Messages", route: "/Messages");
        var gmail = r.SrcConn("Gmail", "email", MoveRig.MailFields());
        r.SrcMailbox("Gmail", gmail);
        r.SrcMcp("files", "npx", "[\"-y\",\"x\"]", env: $"[{{\"name\":\"ACCOUNT\",\"value\":\"{Sid}\",\"secret\":false}},{{\"name\":\"PLAIN\",\"value\":\"p\",\"secret\":false}}]");
        r.SrcCli("gh");
        return r;
    }

    private static IReadOnlyList<SecretItem> Secrets() =>
    [
        new(SecretItem.ConnectionKind, "Twilio", "token", TokenValue),
        new(SecretItem.ConnectionKind, "Twilio", "sid", Sid),
        new(SecretItem.ConnectionKind, "Gmail", "password", "mail-app-value-0012"),
    ];

    private static long Count(MoveRig r, string table) => r.TargetCount($"SELECT count(*) FROM {table}");

    private static void AssertNothingLeft(MoveRig r)
    {
        foreach (var t in new[] { "connections", "apis", "api_commands", "api_teams", "email_integrations", "email_integration_teams", "mcp_servers", "integrations", "move_created", "integration_aliases" })
            Assert.Equal(0, Count(r, t));
        Assert.Empty(r.TargetStore.Keys);
    }

    // ---- rollback

    [Fact]
    public async Task Rollback_RemovesExactlyWhatTheMoveMade_AndTheStoredSecretsWithIt()
    {
        await using var r = await Package(Ct);
        // a Connection that was here before is not touched
        MoveRig.Sql(r.TargetDb, $"INSERT INTO connections (name, store_key, kind, fields, created_at, updated_at) VALUES ('Mine', 'mine', 'secret', '[]', {MoveRig.At})");
        var result = r.Apply(Secrets());
        Assert.NotEmpty(result.Created);
        Assert.NotEmpty(r.TargetStore.Keys);

        var rollback = r.Created.Rollback(MoveRig.MoveId, r.TargetTeam);
        Assert.Equal(result.Created.Count, rollback.Removed.Count);
        Assert.Empty(rollback.Kept);
        Assert.Equal(1, Count(r, "connections"));
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM connections WHERE name = 'Mine'"));
        Assert.Empty(r.TargetStore.Keys);
        foreach (var t in new[] { "apis", "api_commands", "api_teams", "email_integrations", "email_integration_teams", "mcp_servers", "integrations", "move_created" }) Assert.Equal(0, Count(r, t));
    }

    [Fact]
    public async Task Rollback_IsSafeToRunTwice()
    {
        await using var r = await Package(Ct);
        r.Apply(Secrets());
        var first = r.Created.Rollback(MoveRig.MoveId, r.TargetTeam);
        var second = r.Created.Rollback(MoveRig.MoveId, r.TargetTeam);
        Assert.NotEmpty(first.Removed);
        Assert.Empty(second.Removed);
        Assert.Empty(second.Kept);
        AssertNothingLeft(r);
    }

    [Fact]
    public async Task AStopAfterTheRows_AndBeforeAnySecret_LeavesRecordedRowsWithNoSecret_AndRollbackRemovesThem()
    {
        await using var r = await Package(Ct);
        Assert.Throws<StopHere>(() => r.Apply(Secrets(), at => { if (at == "rows") throw new StopHere(at); }));
        Assert.True(Count(r, "connections") >= 2);
        Assert.Equal(Count(r, "connections") + Count(r, "apis") + Count(r, "email_integrations") + Count(r, "mcp_servers") + Count(r, "integrations"), Count(r, "move_created"));
        Assert.Empty(r.TargetStore.Keys);
        r.Created.Rollback(MoveRig.MoveId, r.TargetTeam);
        AssertNothingLeft(r);
    }

    [Fact]
    public async Task AStopAfterASecret_StillFindsTheRow_AndRollbackRemovesTheRowAndTheStoredSecret()
    {
        await using var r = await Package(Ct);
        Assert.Throws<StopHere>(() => r.Apply(Secrets(), at => { if (at.StartsWith("secret:")) throw new StopHere(at); }));
        Assert.NotEmpty(r.TargetStore.Keys);
        r.Created.Rollback(MoveRig.MoveId, r.TargetTeam);
        AssertNothingLeft(r);
    }

    [Fact]
    public async Task AStopAfterTheFirstRow_Rolls_BackJustThatRow()
    {
        await using var r = await Package(Ct);
        Assert.Throws<StopHere>(() => r.Apply(null, at => throw new StopHere(at)));
        Assert.Equal(1, Count(r, "move_created"));
        r.Created.Rollback(MoveRig.MoveId, r.TargetTeam);
        AssertNothingLeft(r);
    }

    [Fact]
    public async Task WhenTheTeamIsDeletedFirst_RollbackStillRemovesTheEntries_ItsLinksAreGone_AndTheAliasesToo()
    {
        await using var r = await Package(Ct);
        MoveRig.Sql(r.TargetDb, $"INSERT INTO apis (name, base_url, kind, created_at, updated_at) VALUES ('Twilio', 'https://x.example.com', 'http', {MoveRig.At})");   // makes the move rename its API
        var result = r.Apply(Secrets());
        Assert.Contains(result.Renamed, x => x.Type == TeamLinks.Api);
        MoveRig.Sql(r.TargetDb, "DELETE FROM teams WHERE id = $t", ("$t", r.TargetTeam));
        Assert.Equal(0, Count(r, "integration_aliases"));
        var rollback = r.Created.Rollback(MoveRig.MoveId);
        Assert.Empty(rollback.Kept);
        Assert.Equal(1, Count(r, "apis"));   // the one that was here
        Assert.Equal(0, Count(r, "move_created"));
        Assert.Empty(r.TargetStore.Keys);
    }

    [Fact]
    public async Task AnEntryAnotherTeamUses_IsKept_ItsRecordIsDropped_AndItsConnectionAndSecretStay()
    {
        await using var r = await Package(Ct);
        var result = r.Apply(Secrets());
        var other = await r.TargetEngine.CreateTeamAsync("Other", ct: Ct);
        var api = result.Created.Single(c => c.Type == TeamLinks.Api);
        MoveRig.Sql(r.TargetDb, "INSERT INTO api_teams (api_id, team_id) VALUES ($i, $t)", ("$i", api.Id), ("$t", other));

        var rollback = r.Created.Rollback(MoveRig.MoveId, r.TargetTeam);
        Assert.Contains(rollback.Kept, k => k.Name == "Twilio" && k.Type == TeamLinks.Api && k.Why == TeamMoveCreated.UsedByOtherTeam);
        Assert.Equal(1, Count(r, "apis"));
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM api_teams WHERE team_id = $t", ("$t", other)));
        Assert.Equal(0, r.TargetCount("SELECT count(*) FROM api_teams WHERE team_id = $t", ("$t", r.TargetTeam)));   // the moved team's own link goes
        // the Connection the kept API uses is kept too, with its secret
        Assert.Equal(TokenValue, r.TargetConnections.Secrets(r.TargetCount("SELECT id FROM connections WHERE name = 'Twilio'"))["token"]);
        Assert.Equal(0, Count(r, "move_created"));
        Assert.Equal(0, Count(r, "email_integrations"));
        Assert.Equal(0, Count(r, "mcp_servers"));
    }

    [Fact]
    public async Task AnEntryOnForEveryTeam_IsKept()
    {
        await using var r = await Package(Ct);
        r.Apply();
        MoveRig.Sql(r.TargetDb, "UPDATE integrations SET enabled_all = 1 WHERE name = 'gh'");
        MoveRig.Sql(r.TargetDb, "UPDATE mcp_servers SET enabled_all = 1");
        var rollback = r.Created.Rollback(MoveRig.MoveId, r.TargetTeam);
        Assert.Equal(["files", "gh"], rollback.Kept.Select(k => k.Name).Order(StringComparer.Ordinal));
        Assert.Equal(1, Count(r, "integrations"));
        Assert.Equal(1, Count(r, "mcp_servers"));
    }

    [Fact]
    public async Task AnotherTeamThatStartsUsingAnEntryWhileTheRollbackWaitsForTheLock_IsSeen_NotRunOver()
    {
        await using var r = await MoveRig.Start(Ct);
        r.SrcApi("Billing", "https://billing.example.com");
        r.Apply();
        var other = await r.TargetEngine.CreateTeamAsync("Other", ct: Ct);
        var apiId = r.TargetCount("SELECT id FROM apis WHERE name = 'Billing'");

        using var blocker = Db.Open(r.TargetDb.ConnectionString);
        using var tx = blocker.BeginTransaction();
        blocker.Exec(tx, "UPDATE apis SET id = id WHERE id = $i;", ("$i", apiId));   // the write lock, held by someone who is about to use the entry
        var rollback = Task.Run(() => r.Created.Rollback(MoveRig.MoveId, r.TargetTeam), Ct);
        await Task.Delay(400, Ct);
        Assert.False(rollback.IsCompleted);
        blocker.Exec(tx, "INSERT INTO api_teams (api_id, team_id) VALUES ($i, $t);", ("$i", apiId), ("$t", other));
        tx.Commit();
        var done = await rollback.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.Equal("Billing", Assert.Single(done.Kept).Name);
        Assert.Equal(1, Count(r, "apis"));
    }

    [Fact]
    public async Task AConnectionThatAnotherTeamStartsUsingWhileTheRollbackWaits_IsKept_SecretIncluded()
    {
        await using var r = await MoveRig.Start(Ct);
        var key = r.SrcConn("Key", "secret", MoveRig.FieldsJson(("token", true, null)));
        r.SrcApi("Billing", "https://billing.example.com", key);
        r.Apply([new(SecretItem.ConnectionKind, "Key", "token", "key-value-0013")]);
        var keyId = r.TargetCount("SELECT id FROM connections WHERE name = 'Key'");
        MoveRig.Sql(r.TargetDb, "DELETE FROM apis");   // the move's API is gone by other means, so the Connection has no user when the rollback starts

        using var blocker = Db.Open(r.TargetDb.ConnectionString);
        using var tx = blocker.BeginTransaction();
        blocker.Exec(tx, "UPDATE connections SET id = id WHERE id = $i;", ("$i", keyId));
        var rollback = Task.Run(() => r.Created.Rollback(MoveRig.MoveId, r.TargetTeam), Ct);
        await Task.Delay(400, Ct);
        Assert.False(rollback.IsCompleted);
        blocker.Exec(tx, "INSERT INTO apis (name, base_url, kind, connection_id, created_at, updated_at) VALUES ('Theirs', 'https://t.example.com', 'http', $c, '2026-01-01', '2026-01-01');", ("$c", keyId));
        tx.Commit();
        var done = await rollback.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.Equal("Key", Assert.Single(done.Kept).Name);
        Assert.Equal("key-value-0013", r.TargetConnections.Secrets(keyId)["token"]);
        Assert.Equal(0, Count(r, "move_created"));
    }

    [Fact]
    public async Task AHostTaskOfAnotherTeamThatTakesAVariableFromTheConnection_KeepsIt()
    {
        await using var r = await MoveRig.Start(Ct);
        var key = r.SrcConn("Key", "secret", MoveRig.FieldsJson(("token", true, null)));
        r.SrcApi("Billing", "https://billing.example.com", key);
        r.Apply();
        var keyId = r.TargetCount("SELECT id FROM connections WHERE name = 'Key'");
        var other = await r.TargetEngine.CreateTeamAsync("Other", ct: Ct);
        MoveRig.Sql(r.TargetDb, "DELETE FROM apis");
        MoveRig.Sql(r.TargetDb, $"INSERT INTO host_tasks (team_id, name, repo, program, args, workdir, timeout_s, env_names, watch, pin_mode, env_from_connections, created_at, updated_at) VALUES ($t, 'job', 'r', 'p', '[]', '.', 60, '[]', '{{}}', 'files', '[{{\"connectionId\":{keyId},\"name\":\"X\"}}]', {MoveRig.At})", ("$t", other));
        var rollback = r.Created.Rollback(MoveRig.MoveId, r.TargetTeam);
        Assert.Equal("Key", Assert.Single(rollback.Kept).Name);
        Assert.Equal(1, Count(r, "connections"));
    }

    // ---- the fingerprint

    [Fact]
    public void FingerprintOf_IsTheHashOfTheJsonArray_NullIsNotEmpty_AndTheOrderMatters()
    {
        Assert.Equal(TeamMoveCreated.FingerprintOf("t", "a", 1L), TeamMoveCreated.FingerprintOf("t", "a", 1L));
        Assert.NotEqual(TeamMoveCreated.FingerprintOf("t", "a", null), TeamMoveCreated.FingerprintOf("t", "a", ""));
        Assert.NotEqual(TeamMoveCreated.FingerprintOf("t", "a", "b"), TeamMoveCreated.FingerprintOf("t", "b", "a"));
        Assert.NotEqual(TeamMoveCreated.FingerprintOf("t", "a"), TeamMoveCreated.FingerprintOf("u", "a"));
        Assert.Matches("^[0-9a-f]{64}$", TeamMoveCreated.FingerprintOf("t"));
    }

    private static (string Stored, string Now) Compare(MoveRig r, string type, string name)
    {
        var row = r.Created.Rows(MoveRig.MoveId).Single(x => x.Type == type && x.Name == name);
        using var c = Db.Open(r.TargetDb.ConnectionString);
        return (row.Fingerprint, TeamMoveCreated.Fingerprint(c, null, type, row.RowId, row.OpenFields) ?? "gone");
    }

    private static void Same(MoveRig r, string type, string name) { var (a, b) = Compare(r, type, name); Assert.Equal(a, b); }

    private static void Differs(MoveRig r, string type, string name) { var (a, b) = Compare(r, type, name); Assert.NotEqual(a, b); }

    [Fact]
    public async Task AConnection_TestedTypedInAndWithItsDroppedValueFilledIn_HasTheSameFingerprint_AnEditedFieldDoesNot()
    {
        await using var r = await Package(Ct);
        r.Apply();   // no secrets: the Account SID is open, the token is missing
        Same(r, TeamLinks.Connection, "Twilio");
        var id = r.TargetCount("SELECT id FROM connections WHERE name = 'Twilio'");
        r.TargetConnections.Save(id, "Twilio", [new("sid", "sid", false, Sid), new("region", "region", false, "us"), new("token", "token", true, null)], new Dictionary<string, string> { ["token"] = TokenValue });
        r.TargetConnections.MarkStatus(id, "works", null);
        Same(r, TeamLinks.Connection, "Twilio");   // a secret typed, a test, and the dropped Account SID filled in by the person
        r.TargetConnections.Save(id, "Twilio", [new("sid", "sid", false, "something else"), new("region", "region", false, "us"), new("token", "token", true, null)], new Dictionary<string, string>());
        Same(r, TeamLinks.Connection, "Twilio");   // an open field is taken by its name only, whatever its value
        r.TargetConnections.Save(id, "Twilio", [new("sid", "sid", false, Sid), new("region", "region", false, "eu"), new("token", "token", true, null)], new Dictionary<string, string>());
        Differs(r, TeamLinks.Connection, "Twilio");
    }

    [Fact]
    public async Task AnOAuthConnection_KeepsItsNameKindClientIdAndAddresses_ARenameChangesIt()
    {
        await using var r = await MoveRig.Start(Ct);
        var oauth = r.SrcConn("Drive", "oauth", MoveRig.FieldsJson(("client_id", false, "client-1"), ("expires_at", false, "1")));
        r.SrcApi("Drive API", "https://drive.example.com", oauth);
        r.Apply();
        void Fields(string clientId) => r.Target("UPDATE connections SET fields = $f, status = 'works' WHERE name = 'Drive'",
            ("$f", MoveRig.FieldsJson(("access_token", true, null), ("client_id", false, clientId), ("expires_at", false, "2"), ("granted_scopes", false, "files"))));
        Fields("client-1");
        Same(r, TeamLinks.Connection, "Drive");
        Fields("client-2");
        Differs(r, TeamLinks.Connection, "Drive");
        Fields("client-1");
        MoveRig.Sql(r.TargetDb, "UPDATE connections SET name = 'Drive2' WHERE name = 'Drive'");
        var row = r.Created.Rows(MoveRig.MoveId).Single(x => x.Name == "Drive");
        using var c = Db.Open(r.TargetDb.ConnectionString);
        Assert.NotEqual(row.Fingerprint, TeamMoveCreated.Fingerprint(c, null, TeamLinks.Connection, row.RowId, row.OpenFields));
    }

    [Fact]
    public async Task AnApi_KeepsItsAddressAuthAndActions_NotWhatASignInATestOrADiscoveryWrites()
    {
        await using var r = await Package(Ct);
        r.Apply();
        MoveRig.Sql(r.TargetDb, "UPDATE apis SET status = 'ok', title = 'Twilio API', spec_url = 'https://s.example.com', discover_runs = 3, updated_at = 'later' WHERE name = 'Twilio'");
        Same(r, TeamLinks.Api, "Twilio");
        var connection = r.TargetCount("SELECT connection_id FROM apis WHERE name = 'Twilio'");
        MoveRig.Sql(r.TargetDb, "UPDATE apis SET connection_id = NULL WHERE name = 'Twilio'");
        Differs(r, TeamLinks.Api, "Twilio");   // the person took its Connection away
        MoveRig.Sql(r.TargetDb, "UPDATE apis SET connection_id = $c WHERE name = 'Twilio'", ("$c", connection));
        Same(r, TeamLinks.Api, "Twilio");
        MoveRig.Sql(r.TargetDb, "UPDATE apis SET docs_url = 'https://docs.example.com' WHERE name = 'Twilio'");
        Differs(r, TeamLinks.Api, "Twilio");
        MoveRig.Sql(r.TargetDb, "UPDATE apis SET docs_url = NULL WHERE name = 'Twilio'");
        Same(r, TeamLinks.Api, "Twilio");
        MoveRig.Sql(r.TargetDb, "UPDATE api_commands SET route = '/Other'");   // a refresh changed its actions
        Differs(r, TeamLinks.Api, "Twilio");
        MoveRig.Sql(r.TargetDb, "UPDATE api_commands SET route = '/Messages'");
        Same(r, TeamLinks.Api, "Twilio");
        MoveRig.Sql(r.TargetDb, "UPDATE apis SET base_url = 'https://evil.example.com' WHERE name = 'Twilio'");
        Differs(r, TeamLinks.Api, "Twilio");   // an edited address
    }

    [Fact]
    public async Task AMailbox_KeepsItsNameAndConnection_AnMcpServerItsCommandArgsAndEnv_AnOpenVariableByNameOnly_ACliItsName()
    {
        await using var r = await Package(Ct);
        r.Apply();
        Same(r, TeamLinks.Email, "Gmail");
        MoveRig.Sql(r.TargetDb, "UPDATE email_integrations SET connection_id = NULL WHERE name = 'Gmail'");
        Differs(r, TeamLinks.Email, "Gmail");

        Same(r, TeamLinks.Mcp, "files");
        MoveRig.Sql(r.TargetDb, "UPDATE mcp_servers SET tools = '[]', status = 'ok', auth = '{\"type\":\"bearer\",\"header\":null}', connection_id = NULL, updated_at = 'later' WHERE name = 'files'");
        Same(r, TeamLinks.Mcp, "files");
        var env = "[{\"name\":\"ACCOUNT\",\"value\":\"typed later\",\"secret\":false},{\"name\":\"PLAIN\",\"value\":\"p\",\"secret\":false}]";
        MoveRig.Sql(r.TargetDb, "UPDATE mcp_servers SET env = $e WHERE name = 'files'", ("$e", env));
        Same(r, TeamLinks.Mcp, "files");   // the dropped one is open: by name only
        MoveRig.Sql(r.TargetDb, "UPDATE mcp_servers SET env = $e WHERE name = 'files'", ("$e", env.Replace("\"p\"", "\"q\"")));
        Differs(r, TeamLinks.Mcp, "files");
        MoveRig.Sql(r.TargetDb, "UPDATE mcp_servers SET env = $e, args = '[\"-y\",\"y\"]' WHERE name = 'files'", ("$e", env));
        Differs(r, TeamLinks.Mcp, "files");

        Same(r, TeamLinks.Cli, "gh");
        MoveRig.Sql(r.TargetDb, "UPDATE integrations SET path = 'C:\\gh.exe', version = '1', manifest = '{}', status = 'ok' WHERE name = 'gh'");
        Same(r, TeamLinks.Cli, "gh");
        MoveRig.Sql(r.TargetDb, "UPDATE integrations SET name = 'gh2' WHERE name = 'gh'");
        var row = r.Created.Rows(MoveRig.MoveId).Single(x => x.Name == "gh");
        using var c = Db.Open(r.TargetDb.ConnectionString);
        Assert.NotEqual(row.Fingerprint, TeamMoveCreated.Fingerprint(c, null, TeamLinks.Cli, row.RowId, row.OpenFields));
    }

    [Fact]
    public async Task TheRecord_HoldsTheOpenFieldsByNameOnly_TheConnectionsUid_AndNoSecret()
    {
        await using var r = await Package(Ct);
        r.Apply(Secrets());
        var twilio = r.Created.Rows(MoveRig.MoveId).Single(x => x.Type == TeamLinks.Connection && x.Name == "Twilio");
        Assert.Equal(["sid"], twilio.OpenFields);
        Assert.Equal(16, twilio.RowUid!.Length);
        Assert.Null(r.Created.Rows(MoveRig.MoveId).Single(x => x.Type == TeamLinks.Api).RowUid);
        var mcp = r.Created.Rows(MoveRig.MoveId).Single(x => x.Type == TeamLinks.Mcp);
        Assert.Equal(["ACCOUNT"], mcp.OpenFields);
        var dump = string.Join("|", r.Created.Rows(MoveRig.MoveId).Select(x => x.Name + x.Fingerprint + string.Join(",", x.OpenFields)));
        Assert.DoesNotContain(Sid, dump);
        Assert.DoesNotContain(TokenValue, dump);
    }
}
