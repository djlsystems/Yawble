using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Integrations;
using Yawble.Core.Storage;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The rules and the mailbox send policy that <c>TeamLinkCreate.Apply</c> writes for the moved team, for created and reused entries: joined with the
/// rules here, checked before the first row, written denies first, never touching another team's rows or the all-teams rows. Two real databases.
/// </summary>
public class TeamLinkRulesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Stamp = "'2026-01-01'";

    private static void Rule(MoveRig r, bool source, string table, string column, long id, long? team, string pattern, string decision) =>
        MoveRig.Sql(source ? r.SourceDb : r.TargetDb, $"INSERT INTO {table} ({column}, team_id, pattern, decision, created_at) VALUES ($i, $t, $p, $d, {Stamp})",
            ("$i", id), ("$t", team), ("$p", pattern), ("$d", decision));

    private static long TargetCli(MoveRig r, string name = "gh") =>
        MoveRig.Sql(r.TargetDb, $"INSERT INTO integrations (kind, name, enabled_all, created_at, updated_at) VALUES ('cli', '{name}', 0, {MoveRig.At})");

    private static List<(string Pattern, string Decision)> Of(MoveRig r, string table, string column, long id, long? team) =>
        QueryPairs(r, $"SELECT pattern, decision FROM {table} WHERE {column} = $i AND team_id IS $t ORDER BY pattern", ("$i", id), ("$t", team));

    private static List<(string, string)> QueryPairs(MoveRig r, string sql, params (string, object?)[] args)
    {
        using var c = new SqliteConnection(r.TargetDb.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        using var rd = cmd.ExecuteReader();
        var list = new List<(string, string)>();
        while (rd.Read()) list.Add((rd.GetString(0), rd.GetString(1)));
        return list;
    }

    /// <summary>A hash of every row of the table that does not belong to the moved team.</summary>
    private static string Others(MoveRig r, params string[] tables)
    {
        var sb = new StringBuilder();
        using var c = new SqliteConnection(r.TargetDb.ConnectionString);
        c.Open();
        foreach (var t in tables)
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"SELECT * FROM {t} WHERE team_id IS NULL OR team_id <> $m ORDER BY 1, 2";
            cmd.Parameters.AddWithValue("$m", r.TargetTeam);
            using var rd = cmd.ExecuteReader();
            while (rd.Read())
            {
                for (var i = 0; i < rd.FieldCount; i++) sb.Append(rd.IsDBNull(i) ? "null" : rd.GetValue(i)).Append('|');
                sb.Append('\n');
            }
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    private static string Decide(MoveRig r, string name, long teamId, params string[] args)
    {
        using var c = new SqliteConnection(r.TargetDb.ConnectionString);
        c.Open();
        var id = (long)new SqliteCommand($"SELECT id FROM integrations WHERE name = '{name}'", c).ExecuteScalar()!;
        var rows = QueryPairs(r, "SELECT pattern, decision FROM integration_rules WHERE integration_id = $i AND team_id = $t", ("$i", id), ("$t", teamId))
            .Select(x => new CliRule(x.Item1, x.Item2, "team")).ToList();
        var global = QueryPairs(r, "SELECT pattern, decision FROM integration_rules WHERE integration_id = $i AND team_id IS NULL", ("$i", id))
            .Select(x => new CliRule(x.Item1, x.Item2, "global")).ToList();
        return CliRules.Decide(args, null, rows, global).Decision;
    }

    // ---- a reused CLI

    [Fact]
    public async Task AReusedCli_GetsTheOldTeamsAllowAskAndDeny_ForThisTeamOnly_OtherRowsAreByteForByteTheSame_AndItIsNotLinked()
    {
        await using var r = await MoveRig.Start(Ct);
        var src = r.SrcCli("gh");
        Rule(r, true, "integration_rules", "integration_id", src, r.SourceTeam, "pr list*", "allow");
        Rule(r, true, "integration_rules", "integration_id", src, r.SourceTeam, "pr merge*", "ask");
        Rule(r, true, "integration_rules", "integration_id", src, r.SourceTeam, "repo delete*", "deny");
        Rule(r, true, "integration_rules", "integration_id", src, null, "issue *", "allow");
        var here = TargetCli(r);
        var other = await r.TargetEngine.CreateTeamAsync("Other", ct: Ct);
        Rule(r, false, "integration_rules", "integration_id", here, null, "pr view*", "allow");
        Rule(r, false, "integration_rules", "integration_id", here, other, "x*", "deny");
        var before = Others(r, "integration_rules");

        var result = r.Apply();
        Assert.Equal(["gh"], result.Reused.Select(x => x.Name));
        Assert.Equal(before, Others(r, "integration_rules"));
        Assert.Equal(
            [("issue *", "allow"), ("pr list*", "allow"), ("pr merge*", "ask"), ("pr view*", "ask"), ("repo delete*", "deny")],
            Of(r, "integration_rules", "integration_id", here, r.TargetTeam));
        var rules = Assert.Single(result.Rules);
        Assert.Equal(("gh", 1, 5, false), (rules.Name, rules.Copied, rules.Written, rules.EveryActionAsks));
        Assert.Empty(rules.NotCarried);
        // the move never links a CLI: the Allow in the Ready box does
        Assert.Equal(0, r.TargetCount("SELECT count(*) FROM integration_teams"));
        Assert.Equal("ask", Decide(r, "gh", r.TargetTeam, "pr", "view", "3"));      // the all-teams allow is copied as an ask
        Assert.Equal("deny", Decide(r, "gh", r.TargetTeam, "repo", "delete", "x"));
    }

    [Fact]
    public async Task ACreatedCli_GetsTheRules_AndIsNotLinked_NothingIsCopiedFromHere()
    {
        await using var r = await MoveRig.Start(Ct);
        var src = r.SrcCli("gh");
        Rule(r, true, "integration_rules", "integration_id", src, r.SourceTeam, "pr list*", "allow");
        Rule(r, true, "integration_rules", "integration_id", src, null, "pr view*", "ask");
        var result = r.Apply();
        var made = Assert.Single(result.Created);
        Assert.Equal([("pr list*", "allow"), ("pr view*", "ask")], Of(r, "integration_rules", "integration_id", made.Id, r.TargetTeam));
        Assert.Empty(Of(r, "integration_rules", "integration_id", made.Id, null));   // no all-teams row is written
        Assert.Equal(0, Assert.Single(result.Rules).Copied);
        Assert.Equal(0, r.TargetCount("SELECT count(*) FROM integration_teams"));
    }

    // ---- an MCP server

    [Fact]
    public async Task AnMcpServer_GetsItsRules_JoinedWithTheAllTeamsRulesHere_AndIsNotLinked()
    {
        await using var r = await MoveRig.Start(Ct);
        var src = r.SrcMcp("files");
        Rule(r, true, "mcp_rules", "server_id", src, r.SourceTeam, "files_read*", "allow");
        var here = MoveRig.Sql(r.TargetDb, $"INSERT INTO mcp_servers (name, command, args, transport, created_at, updated_at) VALUES ('files', 'npx', '[]', 'stdio', {MoveRig.At})");
        Rule(r, false, "mcp_rules", "server_id", here, null, "*delete*", "deny");
        var result = r.Apply();
        Assert.Equal(["files"], result.Reused.Select(x => x.Name));
        // "files_read*" overlaps "*delete*" and has more characters: it would win where the deny must, so it is not carried, and the report names the pattern that caused it
        Assert.Equal([("*delete*", "deny")], Of(r, "mcp_rules", "server_id", here, r.TargetTeam));
        var note = Assert.Single(Assert.Single(result.Rules).NotCarried);
        Assert.Equal(("files_read*", "it overlaps *delete*"), (note.Pattern, note.Why));
        Assert.Single(Of(r, "mcp_rules", "server_id", here, null));
        Assert.Equal(0, r.TargetCount("SELECT count(*) FROM mcp_server_teams"));
    }

    // ---- an API, reused under another name

    private static void TargetAction(MoveRig r, long api, string path, string method = "GET", string route = "/x", string cls = "readonly") =>
        MoveRig.Sql(r.TargetDb, "INSERT INTO api_commands (api_id, path, summary, method, route, params, class, class_source, class_reason, first_seen_at, last_seen_at) VALUES ($a, $p, 's', $m, $r, '{\"type\":\"object\"}', $c, 'method', 'r', '2026-01-01', '2026-01-01')",
            ("$a", api), ("$p", path), ("$m", method), ("$r", route), ("$c", cls));

    [Fact]
    public async Task AReusedApiUnderAnotherName_GetsTheRulesUnderItsNameHere_AnActionThatIsNotHereIsLeftOutAndNamed()
    {
        await using var r = await MoveRig.Start(Ct);
        var src = r.SrcApi("Twilio", "https://api.twilio.com");
        r.SrcAction(src, "GET /Messages", route: "/Messages");
        r.SrcAction(src, "POST /Messages", "POST", "/Messages", "change");
        r.SrcAction(src, "GET /Gone", route: "/Gone");
        Rule(r, true, "api_rules", "api_id", src, r.SourceTeam, "GET /Messages", "allow");
        Rule(r, true, "api_rules", "api_id", src, r.SourceTeam, "POST /Messages", "deny");
        Rule(r, true, "api_rules", "api_id", src, r.SourceTeam, "GET /Gone", "allow");
        var here = MoveRig.Sql(r.TargetDb, $"INSERT INTO apis (name, base_url, kind, created_at, updated_at) VALUES ('Twilio Prod', 'https://api.twilio.com', 'http', {MoveRig.At})");
        TargetAction(r, here, "GET /Messages", route: "/Messages");
        TargetAction(r, here, "POST /Messages", "POST", "/Messages", "change");
        var other = await r.TargetEngine.CreateTeamAsync("Other", ct: Ct);
        MoveRig.Sql(r.TargetDb, "INSERT INTO api_teams (api_id, team_id) VALUES ($i, $t)", ("$i", here), ("$t", other));
        Rule(r, false, "api_rules", "api_id", here, null, "GET /Messages", "ask");
        Rule(r, false, "api_rules", "api_id", here, other, "GET /Messages", "deny");
        var before = Others(r, "api_rules");

        var result = r.Apply();
        Assert.Equal("Twilio Prod", Assert.Single(result.Reused).Name);
        Assert.Equal(before, Others(r, "api_rules"));
        Assert.Equal([("GET /Messages", "allow"), ("POST /Messages", "deny")], Of(r, "api_rules", "api_id", here, r.TargetTeam));
        var rules = Assert.Single(result.Rules);
        Assert.Equal("Twilio Prod", rules.Name);
        var gone = Assert.Single(rules.NotCarried);
        Assert.Equal(("GET /Gone", "allow"), (gone.Pattern, gone.Decision));
        Assert.False(rules.EveryActionAsks);
    }

    [Fact]
    public async Task AnAskThatIsNotAnActionHere_IsAStrictRuleThatCouldNotComeAlong_ForAnApi_TheCarriedAllowsAreDropped()
    {
        await using var r = await MoveRig.Start(Ct);
        var entry = new SetupEntry("api:1", TeamLinks.Api, "Pets", null)
        {
            BaseUrl = "https://pets.example.com",
            Actions = [new SetupAction("GET /pets", "s", "GET", "/pets", null, new System.Text.Json.Nodes.JsonObject(), "readonly", "")],
            Rules = [new SetupRule("GET /pets", "allow"), new SetupRule("GET /missing", "ask")],
        };
        var result = r.Create.Apply(r.Hand(entry));
        var made = Assert.Single(result.Created);
        var rules = Assert.Single(result.Rules);
        Assert.True(rules.EveryActionAsks);
        Assert.Equal(["GET /missing", "GET /pets"], rules.NotCarried.Select(x => x.Pattern).Order(StringComparer.Ordinal));
        Assert.Equal(0, r.TargetCount("SELECT count(*) FROM api_rules WHERE api_id = $i", ("$i", made.Id)));
        Assert.Equal(0, r.TargetCount("SELECT count(*) FROM api_choices WHERE api_id = $i", ("$i", made.Id)));
    }

    // ---- the strict case for a CLI

    [Fact]
    public async Task AStrictRuleTheSourceLeftOut_DropsTheCarriedAllows_AndACliGetsAnAskForEverything()
    {
        await using var r = await MoveRig.Start(Ct);
        var entry = new SetupEntry("cli:1", TeamLinks.Cli, "gh", null)
        {
            Rules = [new SetupRule("pr list*", "allow"), new SetupRule("repo delete*", "deny"), new SetupRule("issue *", "allow", true)],
            StrictRulesLeftOut = true,
        };
        var result = r.Create.Apply(r.Hand(entry));
        var made = Assert.Single(result.Created);
        Assert.Equal([("*", "ask"), ("repo delete*", "deny")], Of(r, "integration_rules", "integration_id", made.Id, r.TargetTeam));
        var rules = Assert.Single(result.Rules);
        Assert.True(rules.EveryActionAsks);
        Assert.Equal(["issue *", "pr list*"], rules.NotCarried.Select(x => x.Pattern).Order(StringComparer.Ordinal));
        Assert.Equal("ask", Decide(r, "gh", r.TargetTeam, "pr", "list"));
        Assert.Equal("deny", Decide(r, "gh", r.TargetTeam, "repo", "delete", "x"));
    }

    [Fact]
    public async Task AnAskThatItsCheckRefuses_IsStrict_AndACliThatAlreadyHasAStarRowDoesNotGetAnotherOne()
    {
        await using var r = await MoveRig.Start(Ct);
        var tooLong = new string('x', 250);
        var entry = new SetupEntry("cli:1", TeamLinks.Cli, "gh", null)
        {
            Rules = [new SetupRule("pr list*", "allow"), new SetupRule(tooLong, "ask"), new SetupRule("*", "deny")],
        };
        var result = r.Create.Apply(r.Hand(entry));
        var made = Assert.Single(result.Created);
        Assert.Equal([("*", "deny")], Of(r, "integration_rules", "integration_id", made.Id, r.TargetTeam));
        var rules = Assert.Single(result.Rules);
        Assert.True(rules.EveryActionAsks);
        Assert.Contains(rules.NotCarried, x => x.Pattern == tooLong && x.Decision == "ask");
    }

    [Fact]
    public async Task AnAllowItsCheckRefuses_IsLeftOutAndNamed_TheOthersAreStillWritten_AndItIsNotStrict()
    {
        await using var r = await MoveRig.Start(Ct);
        var entry = new SetupEntry("cli:1", TeamLinks.Cli, "gh", null)
        {
            Rules = [new SetupRule("pr list*", "allow"), new SetupRule("pr\nlist", "allow"), new SetupRule("pr merge*", "ask")],
        };
        var result = r.Create.Apply(r.Hand(entry));
        var made = Assert.Single(result.Created);
        Assert.Equal([("pr list*", "allow"), ("pr merge*", "ask")], Of(r, "integration_rules", "integration_id", made.Id, r.TargetTeam));
        var rules = Assert.Single(result.Rules);
        Assert.False(rules.EveryActionAsks);
        Assert.Equal("pr\nlist", Assert.Single(rules.NotCarried).Pattern);
    }

    [Fact]
    public async Task AllChecksRunBeforeTheFirstRowIsWritten_ARefusalNeverLeavesHalfOfTheListBehind()
    {
        await using var r = await MoveRig.Start(Ct);
        // the second row fails its check: the first deny is written together with the strict list (an ask for everything), and the allow is dropped, never half of the list
        var entry = new SetupEntry("cli:2", TeamLinks.Cli, "az", null)
        {
            Rules = [new SetupRule("a*", "deny"), new SetupRule(new string('y', 300), "deny"), new SetupRule("b*", "allow")],
        };
        var result = r.Create.Apply(r.Hand(entry));
        var made = Assert.Single(result.Created);
        Assert.Equal([("*", "ask"), ("a*", "deny")], Of(r, "integration_rules", "integration_id", made.Id, r.TargetTeam));
        Assert.True(Assert.Single(result.Rules).EveryActionAsks);
    }

    // ---- the mailbox send policy

    private static SetupEntry Mailbox(string name, SetupSendPolicy policy) => new("email:1", TeamLinks.Email, name, null) { SendPolicy = policy };

    [Fact]
    public async Task AMailboxSendPolicy_IsSetThroughSetSendPolicy_ForTheMovedTeamOnly_CreatedAndReused()
    {
        await using var r = await MoveRig.Start(Ct);
        var policy = new SetupSendPolicy("ask", ["me@example.com", "@example.org"], 7, 3, 1000);
        var created = r.Create.Apply(r.Hand(Mailbox("Notes", policy)));
        var box = Assert.Single(created.Created);
        var now = r.TargetIntegrations.SendPolicy("Notes", r.TargetTeam);
        Assert.Equal(("ask", 7, 3, 1000L), (now.Mode, now.DailyCap, now.RunCap, now.MaxAttachmentBytes));
        Assert.Equal(["me@example.com", "@example.org"], now.Recipients);
        Assert.Null(Assert.Single(created.Rules).PolicyNotWritten);

        // a reused mailbox (same connection settings and account): its other team's policy is the same afterwards
        await using var r2 = await MoveRig.Start(Ct);
        r2.SrcMailbox("Notes", r2.SrcConn("Notes mail", "email", MoveRig.MailFields()));
        var conn = r2.Conn(r2.TargetDb, "Notes mail", "email", MoveRig.MailFields());
        var have = MoveRig.Sql(r2.TargetDb, $"INSERT INTO email_integrations (name, connection_id, created_at, updated_at) VALUES ('Notes box', {conn}, {MoveRig.At})");
        var other = await r2.TargetEngine.CreateTeamAsync("Other", ct: Ct);
        MoveRig.Sql(r2.TargetDb, "INSERT INTO email_integration_teams (email_id, team_id) VALUES ($i, $t)", ("$i", have), ("$t", other));
        MoveRig.Sql(r2.TargetDb, $"INSERT INTO email_send_policies (email_id, team_id, mode, recipients, daily_cap, run_cap, max_attachment_bytes, updated_at) VALUES ($i, $t, 'send', '[\"x@example.com\"]', 9, 9, 9, {Stamp})", ("$i", have), ("$t", other));
        var before = Others(r2, "email_send_policies");
        var request = r2.Request();
        var entry = request.Setup.Entries.Single(e => e.Type == TeamLinks.Email) with { SendPolicy = policy };
        var reusedResult = r2.Create.Apply(request with { Setup = new SetupData([entry], []) });
        Assert.Equal("Notes box", Assert.Single(reusedResult.Reused, x => x.Type == TeamLinks.Email).Name);
        Assert.Equal(before, Others(r2, "email_send_policies"));
        var set = r2.TargetIntegrations.SendPolicy("Notes box", r2.TargetTeam);
        Assert.Equal(("ask", 7), (set.Mode, set.DailyCap));
        Assert.NotEqual(0, box.Id);
    }

    [Fact]
    public async Task APolicyItsChecksRefuse_IsNotWritten_AndNamed_WithoutFailingTheEntry()
    {
        await using var r = await MoveRig.Start(Ct);
        var result = r.Create.Apply(r.Hand(Mailbox("Notes", new SetupSendPolicy("send", ["not an address"], 7, 3, 1000))));
        Assert.Single(result.Created);
        Assert.NotNull(Assert.Single(result.Rules).PolicyNotWritten);
        Assert.Equal(0, r.TargetCount("SELECT count(*) FROM email_send_policies"));
    }

    // ---- the fingerprint, and the rollback

    [Fact]
    public async Task TheFingerprint_IsTheSameBeforeAndAfterTheRulesAreWritten()
    {
        await using var r = await MoveRig.Start(Ct);
        var api = r.SrcApi("Pets", "https://pets.example.com");
        r.SrcAction(api, "GET /pets", route: "/pets");
        Rule(r, true, "api_rules", "api_id", api, r.SourceTeam, "GET /pets", "allow");
        var cli = r.SrcCli("gh");
        Rule(r, true, "integration_rules", "integration_id", cli, r.SourceTeam, "pr list*", "allow");
        var result = r.Apply();
        Assert.Equal(2, result.Rules.Count);
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM api_rules WHERE team_id = $t", ("$t", r.TargetTeam)));
        foreach (var row in r.Created.Rows(MoveRig.MoveId).Where(x => x.Type != TeamLinks.Connection))
        {
            using var c = Db.Open(r.TargetDb.ConnectionString);
            Assert.Equal(row.Fingerprint, TeamMoveCreated.Fingerprint(c, null, row.Type, row.RowId, row.OpenFields));
        }
    }

    [Fact]
    public async Task ARollback_LeavesNoRuleOrPolicyRowBehind_AndAKeptEntryKeepsNoneOfTheMovedTeamsRules()
    {
        await using var r = await MoveRig.Start(Ct);
        var api = r.SrcApi("Pets", "https://pets.example.com");
        r.SrcAction(api, "GET /pets", route: "/pets");
        Rule(r, true, "api_rules", "api_id", api, r.SourceTeam, "GET /pets", "allow");
        var shared = r.SrcApi("Shared", "https://shared.example.com");
        r.SrcAction(shared, "GET /s", route: "/s");
        Rule(r, true, "api_rules", "api_id", shared, r.SourceTeam, "GET /s", "deny");
        var cli = r.SrcCli("gh");
        Rule(r, true, "integration_rules", "integration_id", cli, r.SourceTeam, "pr list*", "allow");
        var mcp = r.SrcMcp("files");
        Rule(r, true, "mcp_rules", "server_id", mcp, r.SourceTeam, "files_read*", "allow");
        r.SrcMailbox("Notes");
        var result = r.Apply();
        Assert.Equal(4, result.Rules.Count);
        var mail = Assert.Single(result.Created, x => x.Type == TeamLinks.Email);
        r.TargetIntegrations.SetSendPolicy("Notes", r.TargetTeam, new System.Text.Json.Nodes.JsonObject { ["mode"] = "ask" });

        // another team starts using "Shared" after the move: it stays, without the moved team's rules
        var other = await r.TargetEngine.CreateTeamAsync("Other", ct: Ct);
        var sharedId = result.Created.Single(x => x.Name == "Shared").Id;
        MoveRig.Sql(r.TargetDb, "INSERT INTO api_teams (api_id, team_id) VALUES ($i, $t)", ("$i", sharedId), ("$t", other));
        MoveRig.Sql(r.TargetDb, $"INSERT INTO api_rules (api_id, team_id, pattern, decision, created_at) VALUES ($i, $t, 'GET /s', 'ask', {Stamp})", ("$i", sharedId), ("$t", other));

        var rollback = r.Created.Rollback(MoveRig.MoveId, r.TargetTeam);
        Assert.Contains(rollback.Kept, k => k.Name == "Shared");
        foreach (var table in new[] { "api_rules", "api_choices", "integration_rules", "mcp_rules", "email_send_policies" })
            Assert.Equal(0, r.TargetCount($"SELECT count(*) FROM {table} WHERE team_id = $t", ("$t", r.TargetTeam)));
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM api_rules WHERE team_id = $t", ("$t", other)));
        Assert.Equal(0, r.TargetCount("SELECT count(*) FROM email_send_policies WHERE email_id = $i", ("$i", mail.Id)));
    }

    // ---- a write that fails after its check passed

    private static SetupEntry PetsApi() => new("api:1", TeamLinks.Api, "Pets", null)
    {
        BaseUrl = "https://pets.example.com",
        Actions =
        [
            new SetupAction("GET /pets", "s", "GET", "/pets", null, new System.Text.Json.Nodes.JsonObject(), "readonly", ""),
            new SetupAction("POST /pets", "s", "POST", "/pets", null, new System.Text.Json.Nodes.JsonObject(), "change", ""),
            new SetupAction("DELETE /pets", "s", "DELETE", "/pets", null, new System.Text.Json.Nodes.JsonObject(), "readonly", ""),
        ],
        Rules = [new SetupRule("GET /pets", "allow"), new SetupRule("POST /pets", "deny"), new SetupRule("DELETE /pets", "ask")],
    };

    private static SetupEntry GhCli() => new("cli:1", TeamLinks.Cli, "gh", null)
    {
        Rules = [new SetupRule("pr list*", "allow"), new SetupRule("repo delete*", "deny"), new SetupRule("pr merge*", "ask")],
    };

    private static void Refuse(MoveRig r, string table, string decision) =>
        MoveRig.Sql(r.TargetDb, $"CREATE TRIGGER refuse_{table}_{decision} BEFORE INSERT ON {table} WHEN NEW.decision = '{decision}' BEGIN SELECT RAISE(ABORT, 'refused'); END");

    private static void NothingLeft(MoveRig r)
    {
        foreach (var table in new[] { "api_rules", "api_choices", "integration_rules", "mcp_rules", "email_send_policies" })
            Assert.Equal(0, r.TargetCount($"SELECT count(*) FROM {table} WHERE team_id = $t", ("$t", r.TargetTeam)));
        Assert.Equal(0, r.TargetCount("SELECT count(*) FROM apis"));
        Assert.Equal(0, r.TargetCount("SELECT count(*) FROM integrations"));
        Assert.Equal(0, r.TargetCount("SELECT count(*) FROM move_created"));
    }

    [Theory]
    [InlineData("cli", "deny")]
    [InlineData("cli", "ask")]
    [InlineData("api", "deny")]
    [InlineData("api", "ask")]
    public async Task ADenyOrAskThatCannotBeWritten_MakesApplyThrow_NoAllowOfTheEntryIsWritten_AndTheRollbackLeavesNothing(string kind, string decision)
    {
        await using var r = await MoveRig.Start(Ct);
        var cli = kind == "cli";
        foreach (var t in cli ? new[] { "integration_rules" } : new[] { "api_choices", "api_rules" }) Refuse(r, t, decision);
        // An API stores an ask only where something else applies to the action (an ask is what applies to an action with no row): an all-teams allow stands here.
        if (!cli && decision == "ask")
            MoveRig.Sql(r.TargetDb, $"CREATE TRIGGER seed_allow AFTER INSERT ON apis BEGIN INSERT INTO api_rules (api_id, team_id, pattern, decision, created_at) VALUES (NEW.id, NULL, 'DELETE /pets', 'allow', {Stamp}); END");
        var ex = Assert.Throws<LinkRuleWriteFailed>(() => r.Create.Apply(r.Hand(cli ? GhCli() : PetsApi())));
        Assert.Equal(decision, ex.Decision);
        Assert.Equal(0, r.TargetCount(cli
            ? "SELECT count(*) FROM integration_rules WHERE decision = 'allow' AND team_id = $t"
            : "SELECT (SELECT count(*) FROM api_choices WHERE decision = 'allow' AND team_id = $t) + (SELECT count(*) FROM api_rules WHERE decision = 'allow' AND team_id = $t)", ("$t", r.TargetTeam)));

        var rollback = r.Created.Rollback(MoveRig.MoveId, r.TargetTeam);
        Assert.Equal([cli ? "gh" : "Pets"], rollback.Removed);
        NothingLeft(r);
    }

    [Fact]
    public async Task AnAllTeamsRuleHereForAnActionTheApiNoLongerHas_IsNotCopied_IsNamed_AndDoesNotMakeEveryActionAsk()
    {
        await using var r = await MoveRig.Start(Ct);
        var src = r.SrcApi("Twilio", "https://api.twilio.com");
        r.SrcAction(src, "GET /Messages", route: "/Messages");
        Rule(r, true, "api_rules", "api_id", src, r.SourceTeam, "GET /Messages", "allow");
        var here = MoveRig.Sql(r.TargetDb, $"INSERT INTO apis (name, base_url, kind, created_at, updated_at) VALUES ('Twilio', 'https://api.twilio.com', 'http', {MoveRig.At})");
        TargetAction(r, here, "GET /Messages", route: "/Messages");
        Rule(r, false, "api_rules", "api_id", here, null, "GET /Gone", "deny");

        var result = r.Apply();
        var rules = Assert.Single(result.Rules);
        Assert.False(rules.EveryActionAsks);
        Assert.Contains(rules.NotCarried, x => x.Pattern == "GET /Gone" && x.Decision == "deny");
        // the carried allow is kept; the deny of the other layer stands where it was
        Assert.Contains(("GET /Messages", "allow"), Of(r, "api_rules", "api_id", here, r.TargetTeam).Concat(QueryPairs(r, "SELECT path, decision FROM api_choices WHERE api_id = $i AND team_id = $t", ("$i", here), ("$t", r.TargetTeam))));
        Assert.Single(Of(r, "api_rules", "api_id", here, null));
    }

    [Fact]
    public async Task NoRuleOrSecretValue_IsInTheRulesReport_ButPatternsAndNames()
    {
        await using var r = await MoveRig.Start(Ct);
        var src = r.SrcCli("gh");
        Rule(r, true, "integration_rules", "integration_id", src, r.SourceTeam, "pr list*", "allow");
        var result = r.Apply();
        var text = System.Text.Json.JsonSerializer.Serialize(result.Rules);
        Assert.Contains("gh", text);
        Assert.DoesNotContain("password", text, StringComparison.OrdinalIgnoreCase);
    }
}
