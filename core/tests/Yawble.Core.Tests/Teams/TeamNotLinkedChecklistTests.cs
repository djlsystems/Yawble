using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// After "Import as a copy", the "Ready on this computer" checklist lists each integration the original team is linked to and
/// the copy is not (kind notLinked): one per sort, cleared when it is linked to the copy, offered to every team or gone.
/// Temp databases and a fake computer; no git, no network.
/// </summary>
public class TeamNotLinkedChecklistTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-notlinked-").FullName;
    private readonly List<IDisposable> _later = [];

    public void Dispose()
    {
        for (var i = _later.Count - 1; i >= 0; i--) _later[i].Dispose();
        try { TestFiles.DeleteTree(_dir); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class Disposer(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    private sealed class Pc
    {
        public required string Root { get; init; }
        public required TempDb Db { get; init; }
        public required BusEngine Engine { get; init; }
        public FakeDependencyProbe Probe { get; } = new();

        public long Sql(string sql)
        {
            using var c = new SqliteConnection(Db.ConnectionString);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql + "; SELECT last_insert_rowid();";
            return (long)cmd.ExecuteScalar()!;
        }

        public long Scalar(string sql)
        {
            using var c = new SqliteConnection(Db.ConnectionString);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            return (long)cmd.ExecuteScalar()!;
        }

        /// <summary>An integration of a sort, not offered to every team unless <paramref name="all"/>; its id.</summary>
        public long Add(string sort, string name, bool all = false)
        {
            const string at = "'2026-01-01', '2026-01-01'";
            var a = all ? 1 : 0;
            return sort switch
            {
                "cli" => Sql($"INSERT INTO integrations (kind, name, enabled_all, created_at, updated_at) VALUES ('cli', '{name}', {a}, {at})"),
                "mcp" => Sql($"INSERT INTO mcp_servers (name, command, enabled_all, created_at, updated_at) VALUES ('{name}', 'x', {a}, {at})"),
                "api" or "website" => Sql($"INSERT INTO apis (name, base_url, kind, enabled_all, created_at, updated_at) VALUES ('{name}', 'https://x.test', '{(sort == "api" ? "http" : "website")}', {a}, {at})"),
                _ => Sql($"INSERT INTO email_integrations (name, enabled_all, created_at, updated_at) VALUES ('{name}', {a}, {at})"),
            };
        }

        public void Link(string sort, long id, long teamId) => Sql(sort switch
        {
            "cli" => $"INSERT INTO integration_teams (integration_id, team_id) VALUES ({id}, {teamId})",
            "mcp" => $"INSERT INTO mcp_server_teams (server_id, team_id) VALUES ({id}, {teamId})",
            "api" or "website" => $"INSERT INTO api_teams (api_id, team_id) VALUES ({id}, {teamId})",
            _ => $"INSERT INTO email_integration_teams (email_id, team_id) VALUES ({id}, {teamId})",
        });

        public async Task<List<(string Kind, string Name, string Fails, string Fix)>> Open(long teamId) =>
            [.. (await Engine.ReadyChecklistAsync(teamId, Ct)).Select(i => (i.Kind, i.Name, i.Fails, i.Fix))];

        public async Task<List<(string Kind, string Name, string Fix)>> NotLinked(long teamId) =>
            [.. (await Open(teamId)).Where(i => i.Kind == "notLinked").Select(i => (i.Kind, i.Name, i.Fix)).OrderBy(i => i.Name, StringComparer.Ordinal)];

        public string LinksOf(long teamId) => string.Join(",", new[]
        {
            Scalar($"SELECT count(*) FROM integration_teams WHERE team_id = {teamId}"), Scalar($"SELECT count(*) FROM mcp_server_teams WHERE team_id = {teamId}"),
            Scalar($"SELECT count(*) FROM api_teams WHERE team_id = {teamId}"), Scalar($"SELECT count(*) FROM email_integration_teams WHERE team_id = {teamId}"),
        });
    }

    private async Task<Pc> NewPc(string name)
    {
        var root = Path.Combine(_dir, name);
        Directory.CreateDirectory(root);
        var db = new TempDb();
        var engine = new BusEngine(new BusStore(db.ConnectionString) { AppDataRoot = root }, new ScriptedRunner(),
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false }) { DrainPoll = TimeSpan.FromMilliseconds(10) };
        engine.Audit = new Yawble.Core.Provenance.AuditLog(db.ConnectionString);
        var pc = new Pc { Root = root, Db = db, Engine = engine };
        engine.DependencyProbe = pc.Probe;
        await engine.StartAsync(Ct);
        _later.Add(db);
        _later.Add(new Disposer(() => engine.DisposeAsync().AsTask().GetAwaiter().GetResult()));
        return pc;
    }

    private async Task<string> Export(Pc pc, long teamId)
    {
        var file = Path.Combine(_dir, $"{Guid.NewGuid():N}.yawble-team");
        await pc.Engine.ExportTeamAsync(teamId, file, Ct, ExportOptions.Essentials);
        return file;
    }

    private static readonly string[] Sorts = ["cli", "mcp", "api", "website", "email"];

    /// <summary>A computer with Alpha offered one integration of each sort (named "<sort>-one"), and Alpha's copy.</summary>
    private async Task<(Pc Pc, long Alpha, long Copy, Dictionary<string, long> Ids)> Copied()
    {
        var pc = await NewPc("pc");
        var alpha = await pc.Engine.CreateTeamAsync("Alpha", ct: Ct);
        var ids = new Dictionary<string, long>();
        foreach (var s in Sorts)
        {
            ids[s] = pc.Add(s, $"{s}-one");
            pc.Link(s, ids[s], alpha);
        }
        var result = await pc.Engine.ImportTeamAsync(await Export(pc, alpha), "Alpha copy", Ct, goAheadAnyway: true, asCopy: true);
        return (pc, alpha, result.TeamId, ids);
    }

    [Fact]
    public async Task ACopy_ListsOneItemPerSort_EachWithItsOwnFix_AndTheOriginalsLinksAreUnchanged()
    {
        var pc = await NewPc("pc");
        var alpha = await pc.Engine.CreateTeamAsync("Alpha", ct: Ct);
        foreach (var s in Sorts) pc.Link(s, pc.Add(s, $"{s}-one"), alpha);
        var before = pc.LinksOf(alpha);
        var file = await Export(pc, alpha);

        var copy = await pc.Engine.ImportTeamAsync(file, "Alpha copy", Ct, goAheadAnyway: true, asCopy: true);

        Assert.Equal(
        [
            ("notLinked", "api-one", "offer api-one to this team in Settings > Integrations > APIs"),
            ("notLinked", "cli-one", "offer cli-one to this team in Settings > Integrations > CLIs"),
            ("notLinked", "email-one", "turn the mailbox email-one on for this team in Settings > Integrations > Connections"),
            ("notLinked", "mcp-one", "offer mcp-one to this team in Settings > Integrations > MCP servers"),
            ("notLinked", "website-one", "offer website-one to this team in Settings > Integrations > APIs"),
        ], await pc.NotLinked(copy.TeamId));
        var item = (await pc.Open(copy.TeamId)).Single(i => i.Name == "cli-one");
        Assert.Equal("Alpha copy's members and scripts cannot use cli-one: it is not offered to this team", item.Fails);
        Assert.Equal(before, pc.LinksOf(alpha));
        Assert.Equal("0,0,0,0", pc.LinksOf(copy.TeamId));
        Assert.Empty(await pc.NotLinked(alpha));
    }

    [Theory]
    [InlineData("cli")]
    [InlineData("mcp")]
    [InlineData("api")]
    [InlineData("website")]
    [InlineData("email")]
    public async Task AnItem_ClearsWhenLinkedToTheCopy_ButNotWhenLinkedToAnotherTeam(string sort)
    {
        var (pc, _, copy, ids) = await Copied();
        var other = await pc.Engine.CreateTeamAsync("Beta", ct: Ct);

        pc.Link(sort, ids[sort], other);
        Assert.Contains(await pc.NotLinked(copy), i => i.Name == $"{sort}-one");

        pc.Link(sort, ids[sort], copy);
        Assert.DoesNotContain(await pc.NotLinked(copy), i => i.Name == $"{sort}-one");
        Assert.Equal(4, (await pc.NotLinked(copy)).Count);
    }

    [Fact]
    public async Task OfferedToEveryTeam_IsNotListed_AndSwitchingToEveryTeamLaterClearsTheItem()
    {
        var pc = await NewPc("pc");
        var alpha = await pc.Engine.CreateTeamAsync("Alpha", ct: Ct);
        var wide = pc.Add("cli", "wide", all: true);
        pc.Link("cli", wide, alpha);
        var later = pc.Add("mcp", "later");
        pc.Link("mcp", later, alpha);

        var copy = await pc.Engine.ImportTeamAsync(await Export(pc, alpha), "Alpha copy", Ct, goAheadAnyway: true, asCopy: true);

        Assert.Equal(["later"], (await pc.NotLinked(copy.TeamId)).Select(i => i.Name));
        pc.Sql($"UPDATE mcp_servers SET enabled_all = 1 WHERE id = {later}");
        Assert.Empty(await pc.NotLinked(copy.TeamId));
    }

    [Fact]
    public async Task ARemovedIntegration_Clears_AndARenamedOneIsStillListedUnderItsNewName()
    {
        var (pc, _, copy, ids) = await Copied();

        pc.Sql($"DELETE FROM integrations WHERE id = {ids["cli"]}");
        pc.Sql($"UPDATE apis SET name = 'renamed' WHERE id = {ids["api"]}");

        var open = await pc.NotLinked(copy);
        Assert.DoesNotContain(open, i => i.Name == "cli-one");
        Assert.DoesNotContain(open, i => i.Name == "api-one");
        Assert.Contains(("notLinked", "renamed", "offer renamed to this team in Settings > Integrations > APIs"), open);
        Assert.Equal("Alpha copy's members and scripts cannot use renamed: it is not offered to this team",
            (await pc.Open(copy)).Single(i => i.Name == "renamed").Fails);
    }

    [Fact]
    public async Task LinkedButItsConnectionNotWorking_IsOnlyTheConnectionItem_AndNotLinkedWithAWorkingConnection_IsOnlyTheNotLinkedItem()
    {
        var pc = await NewPc("pc");
        var alpha = await pc.Engine.CreateTeamAsync("Alpha", ct: Ct);
        var stripe = pc.Add("api", "stripe-api");
        pc.Link("api", stripe, alpha);
        var copy = await pc.Engine.ImportTeamAsync(await Export(pc, alpha), "Alpha copy", Ct, goAheadAnyway: true, asCopy: true);
        var connection = new ReadyItem(TeamReadyChecklist.Secret, "Stripe", "", "", TeamReadyChecklist.ConnectionSubject);
        var listed = (await pc.Engine.ReadyChecklistAsync(copy.TeamId, Ct)).Concat([connection]).ToList();

        // Not linked, the Connection works here: only the notLinked item.
        pc.Probe.Connections.Add((copy.TeamId, "Stripe"));
        pc.Engine.ReadyChecklist.Write(copy.TeamId, listed);
        Assert.Equal([("notLinked", "stripe-api")], (await pc.Open(copy.TeamId)).Where(i => i.Kind != "cliMissing").Select(i => (i.Kind, i.Name)));

        // Linked, the Connection does not work: only the Connection item.
        pc.Link("api", stripe, copy.TeamId);
        pc.Probe.Connections.Clear();
        Assert.Equal([("secret", "Stripe")], (await pc.Open(copy.TeamId)).Where(i => i.Kind != "cliMissing").Select(i => (i.Kind, i.Name)));
    }

    [Fact]
    public async Task ANormalImportAndACopyWhoseOriginalIsNotHere_ListNoNotLinkedItem()
    {
        var source = await NewPc("source");
        var alpha = await source.Engine.CreateTeamAsync("Alpha", ct: Ct);
        source.Link("cli", source.Add("cli", "gh"), alpha);
        var file = await Export(source, alpha);

        var target = await NewPc("target");
        target.Add("cli", "gh");
        var normal = await target.Engine.ImportTeamAsync(file, null, Ct, goAheadAnyway: true);
        var copy = await target.Engine.ImportTeamAsync(file, "Alpha copy", Ct, goAheadAnyway: true, asCopy: true);

        Assert.Empty(await target.NotLinked(normal.TeamId));
        Assert.Empty(await target.NotLinked(copy.TeamId)); // the original (by uid) was the normal import, which has no links here

        // No team here has the file's uid: nothing is listed.
        Assert.Empty(TeamReadyChecklist.NotLinkedItems(target.Db.ConnectionString, Guid.NewGuid(), copy.TeamId));
    }

    [Fact]
    public async Task ACopysHostProgram_KeepsItsBindingToTheConnection_OnTheComputerOfItsOriginal()
    {
        var pc = await NewPc("pc");
        var alpha = await pc.Engine.CreateTeamAsync("Alpha", ct: Ct);
        const string binding = "[{\"name\":\"K\",\"connectionId\":\"7\",\"field\":\"token\",\"connectionName\":\"Stripe\"}]";
        pc.Sql("INSERT INTO host_tasks (team_id, name, repo, program, args, workdir, timeout_s, env_names, watch, pin_mode, created_at, updated_at, env_from_connections) "
            + $"VALUES ({alpha}, 'sync', '', 'tool', '[]', '', 60, '[]', '[]', 'files', 't', 't', '{binding}')");

        var copy = await pc.Engine.ImportTeamAsync(await Export(pc, alpha), "Alpha copy", Ct, goAheadAnyway: true, asCopy: true);

        Assert.Equal(1, pc.Scalar($"SELECT count(*) FROM host_tasks WHERE team_id = {copy.TeamId} AND name = 'sync' AND env_from_connections = '{binding}'"));
    }

    [Fact]
    public void TheKindsEndWithNotLinkedThenNotTested_AndNotLinkedsJsonShapeIsUnchanged()
    {
        Assert.Equal(["notLinked", "notTested"], TeamReadyChecklist.Kinds.TakeLast(2));
        var json = new ReadyItem("notLinked", "gh", "f", "x", "cli", ["3"]).ToJson();
        Assert.Equal(["kind", "name", "fails", "fix"], json.Select(p => p.Key));
    }

    [Fact]
    public async Task TheMigration_KeepsTheOldKindsRows_AcceptsNotLinked_AndRefusesAnUnknownKind()
    {
        var pc = await NewPc("pc");
        var team = await pc.Engine.CreateTeamAsync("Alpha", ct: Ct);
        const string migration = "0119_team_ready_not_linked";
        // Back to the table of 0117: the old CHECK, then the migrator applies 0119.
        pc.Sql("DROP TABLE team_ready_items; CREATE TABLE team_ready_items (team_id INTEGER NOT NULL REFERENCES teams(id) ON DELETE CASCADE, "
            + "kind TEXT NOT NULL CHECK (kind IN ('secret', 'signIn', 'path', 'programWaiting', 'cliMissing')), name TEXT NOT NULL, subject TEXT NOT NULL DEFAULT '', "
            + "fails TEXT NOT NULL, fix TEXT NOT NULL, created_at TEXT NOT NULL, PRIMARY KEY (team_id, kind, name, subject)) STRICT, WITHOUT ROWID; "
            + $"DELETE FROM schema_migrations WHERE name = '{migration}'");
        foreach (var kind in new[] { "secret", "signIn", "path", "programWaiting", "cliMissing" })
            pc.Sql($"INSERT INTO team_ready_items VALUES ({team}, '{kind}', 'n-{kind}', 's', 'f', 'x', 't')");

        Assert.Contains(migration, SchemaMigrator.Migrate(pc.Db.ConnectionString));

        Assert.Equal(5, pc.Scalar("SELECT count(*) FROM team_ready_items"));
        Assert.Equal(1, pc.Scalar("SELECT count(*) FROM team_ready_items WHERE kind = 'signIn' AND name = 'n-signIn' AND subject = 's' AND fails = 'f' AND fix = 'x' AND created_at = 't'"));
        pc.Sql($"INSERT INTO team_ready_items VALUES ({team}, 'notLinked', 'gh', 'cli|3', 'f', 'x', 't')");
        Assert.Throws<SqliteException>(() => pc.Sql($"INSERT INTO team_ready_items VALUES ({team}, 'bogus', 'gh', '', 'f', 'x', 't')"));
        Assert.Throws<SqliteException>(() => pc.Sql($"INSERT INTO team_ready_items VALUES ({team}, 'notLinked', 'gh', 'cli|3', 'f', 'x', 't')")); // the key still holds
    }
}
