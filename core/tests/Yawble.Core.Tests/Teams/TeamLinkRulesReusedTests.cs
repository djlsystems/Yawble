using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Integrations;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// An entry that is reused is joined with the all-teams rules here also when the package has no rule for it, so nothing runs without asking through
/// an all-teams allow that the team's own rows never decided. Two real databases.
/// </summary>
public class TeamLinkRulesReusedTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static List<(string, string)> Pairs(MoveRig r, string sql, params (string, object?)[] args)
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

    private static long HereApi(MoveRig r, string name, string baseUrl, string kind, string path)
    {
        var here = MoveRig.Sql(r.TargetDb, $"INSERT INTO apis (name, base_url, kind, created_at, updated_at) VALUES ($n, $b, $k, {MoveRig.At})", ("$n", name), ("$b", baseUrl), ("$k", kind));
        MoveRig.Sql(r.TargetDb, "INSERT INTO api_commands (api_id, path, summary, method, route, params, class, class_source, class_reason, first_seen_at, last_seen_at) VALUES ($a, $p, 's', 'GET', '/x', '{\"type\":\"object\"}', 'readonly', 'method', 'r', '2026-01-01', '2026-01-01')", ("$a", here), ("$p", path));
        return here;
    }

    private static string Others(MoveRig r)
    {
        var sb = new StringBuilder();
        using var c = new SqliteConnection(r.TargetDb.ConnectionString);
        c.Open();
        foreach (var t in new[] { "integration_rules", "mcp_rules", "api_rules" })
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"SELECT * FROM {t} WHERE team_id IS NULL OR team_id <> $m ORDER BY 1";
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

    [Fact]
    public async Task AReusedCli_WithNoRuleInThePackage_AndAnAllTeamsAllowHere_DoesNotRunWithoutAsking()
    {
        await using var r = await MoveRig.Start(Ct);
        r.SrcCli("gh");
        var here = MoveRig.Sql(r.TargetDb, $"INSERT INTO integrations (kind, name, enabled_all, created_at, updated_at) VALUES ('cli', 'gh', 0, {MoveRig.At})");
        MoveRig.Sql(r.TargetDb, "INSERT INTO integration_rules (integration_id, team_id, pattern, decision, created_at) VALUES ($i, NULL, '*', 'allow', '2026-01-01')", ("$i", here));
        var result = r.Apply();
        Assert.Equal(["gh"], result.Reused.Select(x => x.Name));
        var team = Pairs(r, "SELECT pattern, decision FROM integration_rules WHERE integration_id = $i AND team_id = $t", ("$i", here), ("$t", r.TargetTeam));
        var rows = team.Select(x => new CliRule(x.Item1, x.Item2, "team")).ToList();
        var d = CliRules.Decide(["pr", "merge", "1"], null, rows, [new CliRule("*", "allow", "global")]).Decision;
        Assert.NotEqual("allow", d);
    }

    [Fact]
    public async Task AReusedMcpServer_WithNoRuleInThePackage_AndAnAllTeamsAllowHere_GetsTheRowForTheTeam()
    {
        await using var r = await MoveRig.Start(Ct);
        r.SrcMcp("files");
        var here = MoveRig.Sql(r.TargetDb, $"INSERT INTO mcp_servers (name, command, args, transport, created_at, updated_at) VALUES ('files', 'npx', '[]', 'stdio', {MoveRig.At})");
        MoveRig.Sql(r.TargetDb, "INSERT INTO mcp_rules (server_id, team_id, pattern, decision, created_at) VALUES ($i, NULL, 'files_*', 'allow', '2026-01-01')", ("$i", here));
        r.Apply();
        Assert.NotEmpty(Pairs(r, "SELECT pattern, decision FROM mcp_rules WHERE server_id = $i AND team_id = $t", ("$i", here), ("$t", r.TargetTeam)));
    }

    [Fact]
    public async Task AReusedApi_WithNoRuleInThePackage_AndAnAllTeamsAllowHere_GetsTheRowForTheTeam()
    {
        await using var r = await MoveRig.Start(Ct);
        var src = r.SrcApi("Twilio", "https://api.twilio.com");
        r.SrcAction(src, "GET /Messages", route: "/Messages");
        var here = HereApi(r, "Twilio", "https://api.twilio.com", "http", "GET /Messages");
        MoveRig.Sql(r.TargetDb, "INSERT INTO api_rules (api_id, team_id, pattern, decision, created_at) VALUES ($i, NULL, 'GET /Messages', 'allow', '2026-01-01')", ("$i", here));
        r.Apply();
        Assert.NotEmpty(Pairs(r, "SELECT pattern, decision FROM api_rules WHERE api_id = $i AND team_id = $t", ("$i", here), ("$t", r.TargetTeam)));
    }

    [Fact]
    public async Task AReusedWebsite_WithNoRuleInThePackage_AndAnAllTeamsAllowHere_GetsTheRowForTheTeam()
    {
        await using var r = await MoveRig.Start(Ct);
        var src = r.SrcApi("Docs", "https://docs.example.com", kind: "website");
        r.SrcAction(src, "GET /page", route: "/page");
        var here = HereApi(r, "Docs", "https://docs.example.com", "website", "GET /page");
        MoveRig.Sql(r.TargetDb, "INSERT INTO api_rules (api_id, team_id, pattern, decision, created_at) VALUES ($i, NULL, 'GET /page', 'allow', '2026-01-01')", ("$i", here));
        var result = r.Apply();
        Assert.Equal(["Docs"], result.Reused.Select(x => x.Name));
        Assert.NotEmpty(Pairs(r, "SELECT pattern, decision FROM api_rules WHERE api_id = $i AND team_id = $t", ("$i", here), ("$t", r.TargetTeam)));
    }

    [Fact]
    public async Task AReusedEntry_WithNoRulesOnEitherSide_WritesNoRow_AndHasNoRulesReport()
    {
        await using var r = await MoveRig.Start(Ct);
        r.SrcCli("gh");
        r.SrcMcp("files");
        var cli = MoveRig.Sql(r.TargetDb, $"INSERT INTO integrations (kind, name, enabled_all, created_at, updated_at) VALUES ('cli', 'gh', 0, {MoveRig.At})");
        MoveRig.Sql(r.TargetDb, $"INSERT INTO mcp_servers (name, command, args, transport, created_at, updated_at) VALUES ('files', 'npx', '[]', 'stdio', {MoveRig.At})");
        var src = r.SrcApi("Twilio", "https://api.twilio.com");
        r.SrcAction(src, "GET /Messages", route: "/Messages");
        HereApi(r, "Twilio", "https://api.twilio.com", "http", "GET /Messages");
        var result = r.Apply();
        Assert.Equal(3, result.Reused.Count);
        Assert.Empty(result.Rules);
        Assert.Equal(0, r.TargetCount("SELECT (SELECT count(*) FROM integration_rules) + (SELECT count(*) FROM mcp_rules) + (SELECT count(*) FROM api_rules) + (SELECT count(*) FROM api_choices)"));
        Assert.True(cli > 0);
    }

    [Fact]
    public async Task AReusedEntry_WithNoRuleInThePackage_LeavesOtherTeamsAndAllTeamsRowsByteForByte()
    {
        await using var r = await MoveRig.Start(Ct);
        r.SrcCli("gh");
        var other = await r.TargetEngine.CreateTeamAsync("Other", ct: Ct);
        var here = MoveRig.Sql(r.TargetDb, $"INSERT INTO integrations (kind, name, enabled_all, created_at, updated_at) VALUES ('cli', 'gh', 0, {MoveRig.At})");
        MoveRig.Sql(r.TargetDb, "INSERT INTO integration_rules (integration_id, team_id, pattern, decision, created_at) VALUES ($i, NULL, 'pr view *', 'allow', '2026-01-01'), ($i, NULL, 'repo delete *', 'deny', '2026-01-01'), ($i, $o, 'pr list *', 'ask', '2026-01-01')", ("$i", here), ("$o", other));
        var before = Others(r);
        r.Apply();
        Assert.Equal(before, Others(r));
        Assert.NotEmpty(Pairs(r, "SELECT pattern, decision FROM integration_rules WHERE integration_id = $i AND team_id = $t", ("$i", here), ("$t", r.TargetTeam)));
    }

    [Fact]
    public async Task WithoutAnIntegrationService_AReusedEntryWithAnAllTeamsAllow_MakesApplyThrow_AndOneWithoutRulesDoesNot()
    {
        await using var r = await MoveRig.Start(Ct);
        r.SrcCli("gh");
        var here = MoveRig.Sql(r.TargetDb, $"INSERT INTO integrations (kind, name, enabled_all, created_at, updated_at) VALUES ('cli', 'gh', 0, {MoveRig.At})");
        var bare = new TeamLinkCreate(r.TargetDb.ConnectionString, r.TargetConnections);
        Assert.Single(bare.Apply(r.Request()).Reused);

        MoveRig.Sql(r.TargetDb, "INSERT INTO integration_rules (integration_id, team_id, pattern, decision, created_at) VALUES ($i, NULL, '*', 'allow', '2026-01-01')", ("$i", here));
        var ex = Assert.Throws<LinkRuleWriteFailed>(() => bare.Apply(r.Request()));
        Assert.Equal("allow", ex.Decision);
        Assert.Equal("*", ex.Pattern);
    }
}
