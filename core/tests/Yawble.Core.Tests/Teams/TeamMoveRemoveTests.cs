using Xunit;
using Yawble.Core.Storage;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The guarded Remove of what a move made, after the move is Active: the four conditions in the transaction that deletes, the order (an API that is
/// kept keeps its Connection), the alias rows that stay, the confirmation's list, and the 14 days. Called directly on two real databases.
/// </summary>
public class TeamMoveRemoveTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string Sid = "A" + "C" + string.Concat(Enumerable.Repeat("2b", 16));
    private const string TokenValue = "twilio-auth-value-0011";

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

    private static MoveRemoveResult Remove(MoveRig r, double daysAgo = 0) =>
        r.Created.Remove(MoveRig.MoveId, r.TargetTeam, DateTimeOffset.UtcNow.AddDays(-daysAgo));

    private static MoveKept Kept(MoveRemoveResult result, string name) => Assert.Single(result.Kept, k => k.Name == name);

    [Fact]
    public async Task EverythingTheMoveMade_AndNothingChanged_IsRemoved_WithTheStoredSecrets_AndTheRecordsAreDropped()
    {
        await using var r = await Package(Ct);
        MoveRig.Sql(r.TargetDb, $"INSERT INTO connections (name, store_key, kind, fields, created_at, updated_at) VALUES ('Mine', 'mine', 'secret', '[]', {MoveRig.At})");
        var made = r.Apply(Secrets());
        Assert.NotEmpty(r.TargetStore.Keys);

        var result = Remove(r);
        Assert.Equal(made.Created.Count, result.Removed.Count);
        Assert.Empty(result.Kept);
        Assert.Equal(1, Count(r, "connections"));
        foreach (var t in new[] { "apis", "api_commands", "api_teams", "email_integrations", "mcp_servers", "integrations", "move_created" }) Assert.Equal(0, Count(r, t));
        Assert.Empty(r.TargetStore.Keys);
    }

    [Fact]
    public async Task ATestedConnectionWithASecretTypedAndTheDroppedValueFilledIn_IsStillRemoved_AnOAuthOneThatSignedInAndRefreshedToo()
    {
        await using var r = await Package(Ct);
        var oauth = r.SrcConn("Drive", "oauth", MoveRig.FieldsJson(("clientId", false, "client-1")));
        r.SrcApi("Drive API", "https://drive.example.com", oauth);
        r.Apply();
        var id = r.TargetCount("SELECT id FROM connections WHERE name = 'Twilio'");
        r.TargetConnections.Save(id, "Twilio", [new("sid", "sid", false, Sid), new("region", "region", false, "us"), new("token", "token", true, null)], new Dictionary<string, string> { ["token"] = TokenValue });
        r.TargetConnections.MarkStatus(id, "works", null);
        MoveRig.Sql(r.TargetDb, "UPDATE connections SET fields = '[{\"key\":\"clientId\",\"label\":\"x\",\"secret\":false,\"value\":\"other\"},{\"key\":\"expires\",\"label\":\"e\",\"secret\":false,\"value\":\"1\"}]', status = 'works' WHERE name = 'Drive'");
        MoveRig.Sql(r.TargetDb, "UPDATE mcp_servers SET env = '[{\"name\":\"ACCOUNT\",\"value\":\"typed later\",\"secret\":false},{\"name\":\"PLAIN\",\"value\":\"p\",\"secret\":false}]'");
        Assert.Contains("token", r.TargetStore.Keys.Single(k => k.EndsWith("token", StringComparison.Ordinal)));

        var result = Remove(r);
        Assert.Empty(result.Kept);
        Assert.Contains("Twilio", result.Removed);
        Assert.Contains("Drive", result.Removed);
        Assert.Contains("files", result.Removed);
        Assert.Equal(0, Count(r, "connections"));
        Assert.Empty(r.TargetStore.Keys);
    }

    [Fact]
    public async Task AnEditedAddress_IsKeptAsChanged_AndSoIsTheConnectionItUses_TheRestGoes()
    {
        await using var r = await Package(Ct);
        r.Apply(Secrets());
        MoveRig.Sql(r.TargetDb, "UPDATE apis SET base_url = 'https://other.example.com' WHERE name = 'Twilio'");

        var result = Remove(r);
        Assert.Equal(TeamMoveCreated.KeptChanged, Assert.Single(result.Kept, k => k.Type == TeamLinks.Api).Why);
        // the API that is kept keeps its Connection, with the secret: the order is the reverse of the creation
        var twilioKept = result.Kept.Single(k => k.Type == TeamLinks.Connection);
        Assert.Equal(("Twilio", TeamMoveCreated.KeptUsed), (twilioKept.Name, twilioKept.Why));
        Assert.Equal(TokenValue, r.TargetConnections.Secrets(r.TargetCount("SELECT id FROM connections WHERE name = 'Twilio'"))["token"]);
        Assert.Equal(1, Count(r, "apis"));
        Assert.Equal(0, Count(r, "mcp_servers") + Count(r, "integrations") + Count(r, "email_integrations"));
        Assert.Equal(0, Count(r, "move_created"));
    }

    [Fact]
    public async Task ANewAllTeamsRule_KeepsTheEntry_ForACliAnMcpServerAndAnApi()
    {
        await using var r = await Package(Ct);
        var made = r.Apply();
        var cli = made.Created.Single(c => c.Type == TeamLinks.Cli).Id;
        var mcp = made.Created.Single(c => c.Type == TeamLinks.Mcp).Id;
        var api = made.Created.Single(c => c.Type == TeamLinks.Api).Id;
        MoveRig.Sql(r.TargetDb, "INSERT INTO integration_rules (integration_id, team_id, pattern, decision, created_at) VALUES ($i, NULL, 'pr *', 'allow', '2026-01-01')", ("$i", cli));
        MoveRig.Sql(r.TargetDb, "INSERT INTO mcp_rules (server_id, team_id, pattern, decision, created_at) VALUES ($i, NULL, 'x*', 'deny', '2026-01-01')", ("$i", mcp));
        MoveRig.Sql(r.TargetDb, "INSERT INTO api_rules (api_id, team_id, pattern, decision, created_at) VALUES ($i, NULL, 'GET /Messages', 'deny', '2026-01-01')", ("$i", api));

        var result = Remove(r);
        Assert.All(new[] { "gh", "files", "Twilio" }, n => Assert.Equal(TeamMoveCreated.KeptChanged, result.Kept.First(k => k.Name == n && k.Type != TeamLinks.Connection).Why));
        Assert.Equal(1, Count(r, "integrations"));
        Assert.Equal(1, Count(r, "mcp_servers"));
        Assert.Equal(1, Count(r, "apis"));
    }

    [Fact]
    public async Task AnApiWhoseActionsWereRefreshedAfterTheMove_IsKeptAsChanged()
    {
        await using var r = await Package(Ct);
        r.Apply();
        MoveRig.Sql(r.TargetDb, "UPDATE api_commands SET route = '/Other'");
        var result = Remove(r);
        Assert.Equal(TeamMoveCreated.KeptChanged, Assert.Single(result.Kept, k => k.Type == TeamLinks.Api).Why);
    }

    [Fact]
    public async Task AConnectionDeletedAndMadeAgainUnderTheSameName_IsAnotherRow_AndIsNotRemoved()
    {
        await using var r = await Package(Ct);
        r.Apply();
        MoveRig.Sql(r.TargetDb, "UPDATE connections SET uid = randomblob(16) WHERE name = 'Gmail'");
        MoveRig.Sql(r.TargetDb, "DELETE FROM connections WHERE name = 'Twilio'");
        MoveRig.Sql(r.TargetDb, $"INSERT INTO connections (name, store_key, kind, fields, created_at, updated_at) VALUES ('Twilio', 'again', 'secret', '[]', {MoveRig.At})");

        var result = Remove(r);
        Assert.DoesNotContain(result.Kept, k => k.Name == "Twilio");   // the recorded row is gone; the new one was never the move's
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM connections WHERE name = 'Twilio' AND store_key = 'again'"));
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM connections WHERE name = 'Gmail'"));
        Assert.Equal(TeamMoveCreated.KeptChanged, Kept(result, "Gmail").Why);
    }

    [Fact]
    public async Task AnEntryAnotherTeamUsesOrThatIsOnForEveryTeam_IsKeptAsUsed_AndTheMovedTeamsOwnLinkIsNotAUse()
    {
        await using var r = await Package(Ct);
        var made = r.Apply();
        var other = await r.TargetEngine.CreateTeamAsync("Other", ct: Ct);
        MoveRig.Sql(r.TargetDb, "INSERT INTO api_teams (api_id, team_id) VALUES ($i, $t)", ("$i", made.Created.Single(c => c.Type == TeamLinks.Api).Id), ("$t", other));
        MoveRig.Sql(r.TargetDb, "UPDATE mcp_servers SET enabled_all = 1");

        var result = Remove(r);
        Assert.Equal(TeamMoveCreated.KeptUsed, Kept(result, "files").Why);
        Assert.Equal(TeamMoveCreated.KeptUsed, Assert.Single(result.Kept, k => k.Type == TeamLinks.Api).Why);
        Assert.Contains("gh", result.Removed);          // the moved team's own link is not "another team"
        Assert.Contains("Gmail", result.Removed);
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM api_teams WHERE team_id = $t", ("$t", other)));
    }

    [Fact]
    public async Task AConnectionThatAnotherTeamStartsUsingBetweenTheCheckAndTheDelete_IsKept_SecretIncluded()
    {
        await using var r = await MoveRig.Start(Ct);
        var key = r.SrcConn("Key", "secret", MoveRig.FieldsJson(("token", true, null)));
        r.SrcApi("Billing", "https://billing.example.com", key);
        r.Apply([new(SecretItem.ConnectionKind, "Key", "token", "key-value-0013")]);
        var keyId = r.TargetCount("SELECT id FROM connections WHERE name = 'Key'");
        MoveRig.Sql(r.TargetDb, "DELETE FROM apis");   // the API went by other means, so nothing uses the Connection when Remove starts

        using var blocker = Db.Open(r.TargetDb.ConnectionString);
        using var tx = blocker.BeginTransaction();
        blocker.Exec(tx, "UPDATE connections SET id = id WHERE id = $i;", ("$i", keyId));
        var remove = Task.Run(() => Remove(r), Ct);
        await Task.Delay(400, Ct);
        Assert.False(remove.IsCompleted);
        blocker.Exec(tx, "INSERT INTO apis (name, base_url, kind, connection_id, created_at, updated_at) VALUES ('Theirs', 'https://t.example.com', 'http', $c, '2026-01-01', '2026-01-01');", ("$c", keyId));
        tx.Commit();
        var done = await remove.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.Equal(("Key", TeamMoveCreated.KeptUsed), (Assert.Single(done.Kept).Name, Assert.Single(done.Kept).Why));
        Assert.Equal("key-value-0013", r.TargetConnections.Secrets(keyId)["token"]);
        Assert.Equal(0, Count(r, "move_created"));
    }

    [Fact]
    public async Task AnEntryAnotherTeamStartsUsingWhileRemoveWaitsForTheLock_IsSeen_NotRunOver()
    {
        await using var r = await MoveRig.Start(Ct);
        r.SrcApi("Billing", "https://billing.example.com");
        r.Apply();
        var other = await r.TargetEngine.CreateTeamAsync("Other", ct: Ct);
        var apiId = r.TargetCount("SELECT id FROM apis WHERE name = 'Billing'");

        using var blocker = Db.Open(r.TargetDb.ConnectionString);
        using var tx = blocker.BeginTransaction();
        blocker.Exec(tx, "UPDATE apis SET id = id WHERE id = $i;", ("$i", apiId));
        var remove = Task.Run(() => Remove(r), Ct);
        await Task.Delay(400, Ct);
        Assert.False(remove.IsCompleted);
        blocker.Exec(tx, "INSERT INTO api_teams (api_id, team_id) VALUES ($i, $t);", ("$i", apiId), ("$t", other));
        tx.Commit();
        var done = await remove.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.Equal(("Billing", TeamMoveCreated.KeptUsed), (Assert.Single(done.Kept).Name, Assert.Single(done.Kept).Why));
        Assert.Equal(1, Count(r, "apis"));
    }

    [Fact]
    public async Task TheAliasRowsStay_SetToRemoved_SoAScriptNeverFallsToAnotherEntryOfTheOldName_WhileTheRollbackDeletesThem()
    {
        await using var r = await Package(Ct);
        MoveRig.Sql(r.TargetDb, $"INSERT INTO apis (name, base_url, kind, created_at, updated_at) VALUES ('Twilio', 'https://x.example.com', 'http', {MoveRig.At})");
        var made = r.Apply();
        var renamed = Assert.Single(made.Renamed, x => x.Type == TeamLinks.Api);
        Assert.Equal(1, Count(r, "integration_aliases"));

        var result = Remove(r);
        Assert.Contains(renamed.As, result.Removed);
        Assert.Equal(1, Count(r, "integration_aliases"));
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM integration_aliases WHERE removed = 1 AND target_id IS NULL AND team_id = $t AND alias = 'Twilio'", ("$t", r.TargetTeam)));
        Assert.Equal(1, Count(r, "apis"));   // the one that was here
    }

    [Fact]
    public async Task OnDay14ItWorks_OnDay15ItIsRefusedWithRemoveExpired_AndNothingIsChanged()
    {
        await using var r = await Package(Ct);
        r.Apply();
        var rows = Count(r, "move_created");
        var refused = Assert.Throws<MoveRemoveRefused>(() => Remove(r, 14.01));
        Assert.Equal("remove_expired", refused.Code);
        Assert.Equal(rows, Count(r, "move_created"));
        Assert.Equal(1, Count(r, "apis"));
        Assert.NotEmpty(Remove(r, 13.9).Removed);
        Assert.Equal(0, Count(r, "apis"));
    }

    [Fact]
    public async Task TheRollback_UsesNoFingerprint_ARowThatChangedIsStillRemoved()
    {
        await using var r = await Package(Ct);
        r.Apply();
        MoveRig.Sql(r.TargetDb, "UPDATE apis SET base_url = 'https://other.example.com' WHERE name = 'Twilio'");
        var rollback = r.Created.Rollback(MoveRig.MoveId, r.TargetTeam);
        Assert.Contains("Twilio", rollback.Removed);
        Assert.Equal(0, Count(r, "apis"));
        Assert.Equal(0, Count(r, "move_created"));
    }

    [Fact]
    public async Task RemoveIsSafeToRunTwice_AndAnEntryThatIsGoneAlreadyIsNotAnError()
    {
        await using var r = await Package(Ct);
        r.Apply();
        MoveRig.Sql(r.TargetDb, "DELETE FROM integrations");
        var first = Remove(r);
        Assert.DoesNotContain("gh", first.Removed);
        var second = Remove(r);
        Assert.Empty(second.Removed);
        Assert.Empty(second.Kept);
    }

    // ---- the confirmation

    [Fact]
    public async Task ThePreview_ListsEachEntryWithItsSecret_TheScriptsWatchesAndProgramsThatNameIt_AndWhatWillBeKept_AndChangesNothing()
    {
        await using var r = await Package(Ct);
        r.Apply(Secrets());
        var twilio = r.TargetCount("SELECT id FROM connections WHERE name = 'Twilio'");
        MoveRig.Sql(r.TargetDb, "UPDATE apis SET base_url = 'https://other.example.com' WHERE name = 'Twilio'");
        MoveRig.Sql(r.TargetDb, $"INSERT INTO watches (team_id, name, integration, args, key_field, event_name, interval_sec, created_at, updated_at) VALUES ($t, 'new-messages', 'twilio', '[]', 'id', 'sms', 60, {MoveRig.At})", ("$t", r.TargetTeam));
        MoveRig.Sql(r.TargetDb, $"INSERT INTO host_tasks (team_id, name, repo, program, args, workdir, timeout_s, env_names, watch, pin_mode, env_from_connections, created_at, updated_at) VALUES ($t, 'job', 'r', 'p', '[]', '.', 60, '[]', '{{}}', 'files', '[{{\"connectionId\":{twilio},\"name\":\"X\"}}]', {MoveRig.At})", ("$t", r.TargetTeam));
        var before = (Count(r, "connections"), Count(r, "apis"), Count(r, "move_created"), r.TargetStore.Keys.Count);

        var items = r.Created.Preview(MoveRig.MoveId, r.TargetTeam, _ => [("daily", "const t = await integration('Twilio').call('GET /Messages')"), ("other", "integration(\"Gmail\")"), ("unrelated", "log('x')")]);
        Assert.Equal(before, (Count(r, "connections"), Count(r, "apis"), Count(r, "move_created"), r.TargetStore.Keys.Count));

        var api = items.Single(i => i.Type == TeamLinks.Api);
        Assert.Equal(["daily"], api.Scripts);
        Assert.Equal(["new-messages"], api.Watches);
        Assert.Equal(TeamMoveCreated.KeptChanged, api.Keep);
        var conn = items.Single(i => i.Type == TeamLinks.Connection && i.Name == "Twilio");
        Assert.True(conn.HoldsSecret);
        Assert.Equal(["job"], conn.Programs);
        Assert.Equal(TeamMoveCreated.KeptUsed, conn.Keep);   // the API that is kept keeps it
        var gmail = items.Single(i => i.Type == TeamLinks.Connection && i.Name == "Gmail");
        Assert.True(gmail.HoldsSecret);
        Assert.Null(gmail.Keep);
        Assert.Equal(["other"], items.Single(i => i.Type == TeamLinks.Email).Scripts);
        Assert.False(items.Single(i => i.Type == TeamLinks.Cli).HoldsSecret);
        // the same call afterwards: what the preview said is what Remove does
        var result = Remove(r);
        Assert.Equal(items.Where(i => i.Keep is null).Select(i => i.Name).Order(StringComparer.Ordinal), result.Removed.Order(StringComparer.Ordinal));
        Assert.Equal(items.Where(i => i.Keep is not null).Select(i => i.Name).Order(StringComparer.Ordinal), result.Kept.Select(k => k.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ThePreview_HoldsNoSecretValue()
    {
        await using var r = await Package(Ct);
        r.Apply(Secrets());
        var text = System.Text.Json.JsonSerializer.Serialize(r.Created.Preview(MoveRig.MoveId, r.TargetTeam));
        Assert.DoesNotContain(TokenValue, text);
        Assert.DoesNotContain("mail-app-value-0012", text);
    }

    // ---- dropping the records

    [Fact]
    public async Task Drop_RemovesTheRowsOfOneMoveOnly_AndDropIfExpiredOnlyAfter14Days()
    {
        await using var r = await Package(Ct);
        r.Apply();
        MoveRig.Sql(r.TargetDb, "INSERT INTO move_created (move_id, type, row_id, name, made_at, fingerprint) VALUES ('another-move-01', 'cli', 99, 'zz', '2026-01-01', 'f')");
        var mine = r.Created.Rows(MoveRig.MoveId).Count;
        Assert.False(r.Created.DropIfExpired(MoveRig.MoveId, DateTimeOffset.UtcNow.AddDays(-13)));
        Assert.Equal(mine + 1, Count(r, "move_created"));
        Assert.True(r.Created.DropIfExpired(MoveRig.MoveId, DateTimeOffset.UtcNow.AddDays(-15)));
        Assert.Equal(1, Count(r, "move_created"));
        Assert.Equal(1, r.Created.Drop("another-move-01"));
        Assert.Equal(0, Count(r, "move_created"));
        Assert.Equal(1, Count(r, "apis"));   // dropping the record removes no entry
    }
}
