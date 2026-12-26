using System.Text.Json.Nodes;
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
    public async Task ATestedConnectionWithASecretTypedAndTheDroppedValueFilledIn_IsStillRemoved_AnOAuthOneThatWasRefreshedToo()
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
        Assert.Equal(["Twilio", "Twilio"], r.Created.Rows(MoveRig.MoveId).Select(x => x.Name));   // the records of the two that were kept stay; the others went with their entries
        Assert.Equal(2, Count(r, "move_created"));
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
        Assert.DoesNotContain(result.Kept, k => k.Type == TeamLinks.Connection && k.Name == "Twilio");   // the recorded row is gone; the new one was never the move's
        Assert.Equal(TeamMoveCreated.KeptChanged, Assert.Single(result.Kept, k => k.Type == TeamLinks.Api).Why);   // the person took the API's Connection away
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

    // ---- an entry that a second move reused and that waits for the person's Allow

    /// <summary>
    /// The first move makes gh and an MCP server with its Connection; a second move (another team) reuses both. Neither is linked to that team. With
    /// <paramref name="rules"/> it has a deny rule for each; with <paramref name="ready"/> its open Ready items. The first team has its own of both.
    /// </summary>
    private static async Task<(MoveRig Rig, long Second)> TwoMoves(bool rules, bool ready)
    {
        var r = await MoveRig.Start(Ct);
        var key = r.SrcConn("Key", "secret", MoveRig.FieldsJson(("account", false, "alpha"), ("TOKEN", true, null)));   // with a known account the server is the same one for both moves
        var files = r.SrcMcp("files", "npx", "[\"-y\",\"x\"]", env: "[{\"name\":\"TOKEN\",\"value\":null,\"secret\":true}]", connection: key);
        var gh = r.SrcCli("gh");
        if (rules)
        {
            r.Source("INSERT INTO integration_rules (integration_id, team_id, pattern, decision, created_at) VALUES ($i, $t, 'repo delete *', 'deny', '2026-01-01')", ("$i", gh), ("$t", r.SourceTeam));
            r.Source("INSERT INTO mcp_rules (server_id, team_id, pattern, decision, created_at) VALUES ($i, $t, '*delete*', 'deny', '2026-01-01')", ("$i", files), ("$t", r.SourceTeam));
        }
        var checklist = new TeamReadyChecklist(r.TargetDb.ConnectionString);
        var request = r.Request([new(SecretItem.ConnectionKind, "Key", "TOKEN", TokenValue)]);
        var first = r.Create.Apply(request);
        Assert.Equal(["Key", "files", "gh"], first.Created.Select(m => m.Name).Order(StringComparer.Ordinal));
        checklist.WriteMoveItems(r.TargetTeam, request.Setup, first, _ => { });

        var second = await r.TargetEngine.CreateTeamAsync("Second", ct: Ct);
        request = r.Request(moveId: "move-test-0002") with { TeamId = second };
        var reused = r.Create.Apply(request);
        Assert.Equal(["files", "gh"], reused.Reused.Where(m => m.Type != TeamLinks.Connection).Select(m => m.Name).Order(StringComparer.Ordinal));
        if (ready) Assert.Equal(2, checklist.WriteMoveItems(second, request.Setup, reused, _ => { }).Count(i => i.Kind == TeamReadyChecklist.NotLinked));
        Assert.Equal(0, r.TargetCount("SELECT (SELECT count(*) FROM integration_teams) + (SELECT count(*) FROM mcp_server_teams)"));
        return (r, second);
    }

    private static long DeniesOf(MoveRig r, long team) => r.TargetCount(
        "SELECT (SELECT count(*) FROM integration_rules WHERE team_id = $t AND decision = 'deny') + (SELECT count(*) FROM mcp_rules WHERE team_id = $t AND decision = 'deny')", ("$t", team));

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task WhatASecondMoveReused_IsKeptByRemove_AndThePreviewSaysSo_UntilThatTeamIsDeleted(bool rules, bool ready)
    {
        var (r, second) = await TwoMoves(rules, ready);
        await using var _ = r;
        var preview = r.Created.Preview(MoveRig.MoveId, r.TargetTeam);
        Assert.All(preview, i => Assert.Equal(TeamMoveCreated.KeptUsed, i.Keep));

        var result = Remove(r);
        Assert.Empty(result.Removed);
        Assert.Equal(["Key", "files", "gh"], result.Kept.Select(k => k.Name).Order(StringComparer.Ordinal));
        Assert.All(result.Kept, k => Assert.Equal(TeamMoveCreated.KeptUsed, k.Why));
        Assert.Equal(rules ? 2 : 0, DeniesOf(r, second));
        Assert.Equal(TokenValue, r.TargetConnections.Secrets(r.TargetCount("SELECT id FROM connections WHERE name = 'Key'"))["TOKEN"]);

        r.TargetIntegrations.ForgetTeam(second, "Second");
        MoveRig.Sql(r.TargetDb, "DELETE FROM teams WHERE id = $t", ("$t", second));
        Assert.All(r.Created.Preview(MoveRig.MoveId, r.TargetTeam), i => Assert.Null(i.Keep));   // the first team's own rules and items are no use
        Assert.Equal(3, Remove(r).Removed.Count);
        Assert.Empty(r.TargetStore.Keys);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public async Task WhatASecondMoveReused_IsKeptByARollback_WithThatTeamsRules(bool rules, bool ready, bool teamGoneFirst)
    {
        var (r, second) = await TwoMoves(rules, ready);
        await using var _ = r;
        if (teamGoneFirst) MoveRig.Sql(r.TargetDb, "DELETE FROM teams WHERE id = $t", ("$t", r.TargetTeam));
        var rollback = r.Created.Rollback(MoveRig.MoveId, teamGoneFirst ? null : r.TargetTeam);
        Assert.Empty(rollback.Removed);
        Assert.Equal(["Key", "files", "gh"], rollback.Kept.Select(k => k.Name).Order(StringComparer.Ordinal));
        Assert.Equal(rules ? 2 : 0, DeniesOf(r, second));
        Assert.Equal(0, DeniesOf(r, r.TargetTeam));
        Assert.NotEmpty(r.TargetStore.Keys);
    }

    [Fact]
    public async Task WithNothingOfTheSecondTeam_TheFirstTeamsOwnRulesAndItems_DoNotKeepWhatItsMoveMade()
    {
        var (r, _) = await TwoMoves(rules: false, ready: false);
        await using var __ = r;
        MoveRig.Sql(r.TargetDb, "INSERT INTO integration_rules (integration_id, team_id, pattern, decision, created_at) SELECT id, $t, 'pr *', 'deny', '2026-01-01' FROM integrations", ("$t", r.TargetTeam));
        Assert.Empty(Remove(r).Kept);
    }

    [Fact]
    public async Task AMailboxWithAnotherTeamsSendPolicy_AndAnApiWithAnotherTeamsRule_AreKeptAsUsed()
    {
        await using var r = await Package(Ct);
        var made = r.Apply();
        var other = await r.TargetEngine.CreateTeamAsync("Other", ct: Ct);
        MoveRig.Sql(r.TargetDb, "INSERT INTO api_rules (api_id, team_id, pattern, decision, created_at) VALUES ($i, $t, 'GET /Messages', 'deny', '2026-01-01')", ("$i", made.Created.Single(c => c.Type == TeamLinks.Api).Id), ("$t", other));
        r.TargetIntegrations.SetSendPolicy("Gmail", other, new JsonObject { ["mode"] = "ask", ["recipients"] = new JsonArray() });
        var result = Remove(r);
        Assert.All(new[] { TeamLinks.Api, TeamLinks.Email }, t => Assert.Equal(TeamMoveCreated.KeptUsed, Assert.Single(result.Kept, k => k.Type == t).Why));
        Assert.Contains("gh", result.Removed);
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
        Assert.Equal(1, Count(r, "move_created"));   // the record of the kept Connection stays; the API went by other means and its record with the Remove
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
        Assert.Equal(0, Count(r, "move_created"));   // the one that was gone lost its record too
    }

    [Fact]
    public async Task ARecordOfAKeptEntryStays_SoASecondRemoveKeepsItAgain_UntilItCanGo()
    {
        await using var r = await Package(Ct);
        r.Apply(Secrets());
        var other = await r.TargetEngine.CreateTeamAsync("Other", ct: Ct);
        MoveRig.Sql(r.TargetDb, "INSERT INTO api_teams (api_id, team_id) SELECT id, $t FROM apis WHERE name = 'Twilio'", ("$t", other));
        var first = Remove(r);
        var second = Remove(r);
        Assert.Empty(second.Removed);
        Assert.Equal(first.Kept.Select(k => (k.Type, k.Name, k.Why)), second.Kept.Select(k => (k.Type, k.Name, k.Why)));
        Assert.Equal(2, Count(r, "move_created"));
        MoveRig.Sql(r.TargetDb, "DELETE FROM api_teams WHERE team_id = $t", ("$t", other));   // the other team stops using it
        var third = Remove(r);
        Assert.Equal(["Twilio", "Twilio"], third.Removed);
        Assert.Equal(0, Count(r, "move_created"));
    }

    // ---- a field or variable that came without a value and is typed here

    private static string? Keep(MoveRig r, string type, string name) =>
        r.Created.Preview(MoveRig.MoveId, r.TargetTeam).Single(i => i.Type == type && i.Name == name).Keep;

    private static JsonObject Plain(string nameKey, string name, string value) => new() { [nameKey] = name, ["label"] = name, ["secret"] = false, ["value"] = value };

    private static Task SaveConnection(MoveRig r, string name, string region, string zone, string? newName = null) =>
        r.TargetIntegrations.DispatchAsync("integrations.connectionSave", new JsonObject
        {
            ["id"] = r.TargetCount("SELECT id FROM connections WHERE name = $n", ("$n", name)), ["name"] = newName ?? name,
            ["fields"] = new JsonArray(Plain("key", "region", region), Plain("key", "zone", zone), new JsonObject { ["key"] = "token", ["label"] = "token", ["secret"] = true }),
            ["secrets"] = new JsonObject { ["token"] = TokenValue },
        }, Ct);

    private static Task SaveServer(MoveRig r, string mode, string zone) =>
        r.TargetIntegrations.DispatchAsync("integrations.mcpSave", new JsonObject
        {
            ["name"] = "files", ["command"] = "npx", ["secrets"] = new JsonObject(),
            ["env"] = new JsonArray(Plain("name", "MODE", mode), Plain("name", "ZONE", zone)),
        }, Ct);

    /// <summary>A Connection and an MCP server, each with a plain value that came and one that is <paramref name="empty"/>.</summary>
    private static async Task<MoveRig> WithEmpty(string empty)
    {
        var r = await MoveRig.Start(Ct);
        r.SrcApi("Key API", "https://key.example.com", r.SrcConn("Key", "secret", MoveRig.FieldsJson(("region", false, "us"), ("zone", false, empty), ("token", true, null))));
        r.SrcMcp("files", "npx", "[\"x\"]", env: new JsonArray(Plain("name", "MODE", "fast"), Plain("name", "ZONE", empty)).ToJsonString());
        return r;
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task APlainFieldOrVariableThatCameEmptyOrWithOnlySpaces_AndIsTypedHere_IsNotAChange_AndTheEntryIsRemoved(string empty)
    {
        await using var r = await WithEmpty(empty);
        var made = r.Apply();
        // only the record names it: the row holds what came, and nothing is listed as left out
        Assert.Equal(["zone"], r.Created.Rows(MoveRig.MoveId).Single(x => x.Type == TeamLinks.Connection).OpenFields);
        Assert.Equal(["ZONE"], r.Created.Rows(MoveRig.MoveId).Single(x => x.Type == TeamLinks.Mcp).OpenFields);
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM connections WHERE json_extract(fields, '$[1].value') = $v", ("$v", empty)));
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM mcp_servers WHERE json_extract(env, '$[1].value') = $v", ("$v", empty)));
        Assert.Empty(Assert.Single(made.Missing).OpenFields);
        Assert.Empty(made.SecretsDropped);

        await SaveConnection(r, "Key", "us", "typed-zone");
        await SaveServer(r, "fast", "typed-zone");
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM connections WHERE json_extract(fields, '$[1].value') = 'typed-zone'"));
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM mcp_servers WHERE json_extract(env, '$[1].value') = 'typed-zone'"));

        Assert.Null(Keep(r, TeamLinks.Connection, "Key"));
        Assert.Null(Keep(r, TeamLinks.Mcp, "files"));
        var result = Remove(r);
        Assert.Empty(result.Kept);
        Assert.Equal(0, Count(r, "connections") + Count(r, "mcp_servers"));
        Assert.Empty(r.TargetStore.Keys);
    }

    [Fact]
    public async Task APlainValueThatCameAndIsEdited_AndARenamedConnection_AreStillChanged()
    {
        await using var r = await WithEmpty("");
        r.SrcApi("Named API", "https://named.example.com", r.SrcConn("Named", "secret", MoveRig.FieldsJson(("region", false, "us"), ("zone", false, ""), ("token", true, null))));
        r.Apply();
        MoveRig.Sql(r.TargetDb, "DELETE FROM apis");   // so that no use of the Connections is the reason
        await SaveConnection(r, "Key", "eu", "typed-zone");
        await SaveConnection(r, "Named", "us", "", newName: "Renamed");
        await SaveServer(r, "slow", "typed-zone");

        Assert.Equal(TeamMoveCreated.KeptChanged, Keep(r, TeamLinks.Connection, "Key"));
        Assert.Equal(TeamMoveCreated.KeptChanged, Keep(r, TeamLinks.Connection, "Named"));
        Assert.Equal(TeamMoveCreated.KeptChanged, Keep(r, TeamLinks.Mcp, "files"));
        var result = Remove(r);
        Assert.Empty(result.Removed);
        Assert.Equal(2, Count(r, "connections"));
        Assert.Equal(1, Count(r, "mcp_servers"));
    }

    [Fact]
    public async Task AMailboxThatCameWithoutAUserName_WhosePasswordIsTyped_IsNotAChange()
    {
        await using var r = await MoveRig.Start(Ct);
        r.SrcMailbox("Mail", r.SrcConn("Mail", "email", MoveRig.MailFields().Replace("\"key\":\"user\",\"label\":\"user\",\"secret\":false,\"value\":\"me@example.com\"", "\"key\":\"user\",\"label\":\"user\",\"secret\":false,\"value\":\"\"", StringComparison.Ordinal)));
        r.Apply();
        Assert.Equal(["user"], r.Created.Rows(MoveRig.MoveId).Single(x => x.Type == TeamLinks.Connection).OpenFields);
        // the save fills the user name in with the address
        await r.TargetIntegrations.DispatchAsync("integrations.connectionSave", new JsonObject
        {
            ["kind"] = "email", ["id"] = r.TargetCount("SELECT id FROM connections"), ["password"] = "mail-app-value-0014",
        }, Ct);
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM connections, json_each(fields) f WHERE json_extract(f.value, '$.key') = 'user' AND json_extract(f.value, '$.value') = 'me@example.com'"));

        Assert.Null(Keep(r, TeamLinks.Connection, "Mail"));
        Assert.Empty(Remove(r).Kept);
        Assert.Equal(0, Count(r, "connections"));
    }

    // ---- the confirmation

    [Fact]
    public async Task ThePreview_FindsAnAliasThatNeedsItsKind_OnlyWhereItIsWrittenWithIt()
    {
        await using var r = await Package(Ct);
        var made = r.Apply();
        var mailbox = made.Created.Single(m => m.Type == TeamLinks.Email).Id;
        MoveRig.Sql(r.TargetDb, "INSERT INTO integration_aliases (team_id, alias, kind, target_id, removed, kind_only, created_at) VALUES ($t, 'Texts', 'email', $i, 0, 1, '2026-01-01')", ("$t", r.TargetTeam), ("$i", mailbox));
        foreach (var (watch, integration) in new[] { ("plain", "Texts"), ("with-kind", "email:texts") })
            MoveRig.Sql(r.TargetDb, $"INSERT INTO watches (team_id, name, integration, args, key_field, event_name, interval_sec, created_at, updated_at) VALUES ($t, $n, $i, '[]', 'id', 'sms', 60, {MoveRig.At})",
                ("$t", r.TargetTeam), ("$n", watch), ("$i", integration));

        var items = r.Created.Preview(MoveRig.MoveId, r.TargetTeam, _ => [("plain", "integration('Texts')"), ("with kind", "integration('email:Texts')"), ("the api", "integration('api:Texts')")]);
        var item = items.Single(i => i.Type == TeamLinks.Email);
        Assert.Equal(["with kind"], item.Scripts);
        Assert.Equal(["with-kind"], item.Watches);
    }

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
