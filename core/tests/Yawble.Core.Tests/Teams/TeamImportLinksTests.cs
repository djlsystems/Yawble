using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Integrations;
using Yawble.Core.Provenance;
using Yawble.Core.Storage;
using Yawble.Core.Tasks;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The import links what the person chose (importStart and importApply's links): each sort, for a copy; what is left for later and what
/// fails is one Ready-box item per entry; teams.readyLink links such an item; a bad choice is refused before anything is imported; a
/// missing Connection with a valid choice does not refuse the import. Temp databases and a fake computer; no git, no network.
/// </summary>
public partial class TeamImportLinksTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-importlinks-").FullName;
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

        /// <summary>Set with <c>programs</c>: this computer's Connections (secrets in memory) and its host programs, over the same database.</summary>
        public Yawble.Core.Connections.ConnectionService? Conns { get; set; }
        public HostTaskService? Programs { get; set; }

        public const string Secret = "program-secret-value-0123456789";

        /// <summary>A real Connection with one secret field that holds a value.</summary>
        public long NewConnection(string name, string field = "token") =>
            Conns!.Save(null, name, [new Yawble.Core.Connections.ConnectionField(field, field, true, null)], new Dictionary<string, string> { [field] = Secret }).Id;

        public void AddProgram(long teamId, string name, string bindingsJson) =>
            Sql("INSERT INTO host_tasks (team_id, name, repo, program, args, workdir, timeout_s, env_names, watch, pin_mode, created_at, updated_at, env_from_connections) "
                + $"VALUES ({teamId}, '{name}', '', 'tool', '[]', '', 60, '[]', '[]', 'files', 't', 't', '{bindingsJson}')");

        public static string Binding(string variable, long id, string connectionName, string field = "token") =>
            $"{{\"name\":\"{variable}\",\"connectionId\":\"{id}\",\"field\":\"{field}\",\"connectionName\":\"{connectionName}\"}}";

        public IReadOnlyList<EnvBinding> Bindings(long teamId, string program) => Programs!.Store.Task(teamId, program)!.Def.EnvFromConnections;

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

        public long Add(string sort, string name)
        {
            const string at = "'2026-01-01', '2026-01-01'";
            return sort switch
            {
                "cli" => Sql($"INSERT INTO integrations (kind, name, enabled_all, created_at, updated_at) VALUES ('cli', '{name}', 0, {at})"),
                "mcp" => Sql($"INSERT INTO mcp_servers (name, command, enabled_all, created_at, updated_at) VALUES ('{name}', 'x', 0, {at})"),
                "api" or "website" => Sql($"INSERT INTO apis (name, base_url, kind, enabled_all, created_at, updated_at) VALUES ('{name}', 'https://x.test', '{(sort == "api" ? "http" : "website")}', 0, {at})"),
                _ => AddMailbox(name),
            };
        }

        /// <summary>A mailbox: its Connection names the servers and the account, which is what makes its service known.</summary>
        private long AddMailbox(string name)
        {
            const string fields = """[{"key":"imapHost","label":"IMAP","secret":false,"value":"imap.x.test"},{"key":"imapPort","label":"IMAP port","secret":false,"value":"993"},{"key":"smtpHost","label":"SMTP","secret":false,"value":"smtp.x.test"},{"key":"smtpPort","label":"SMTP port","secret":false,"value":"587"},{"key":"username","label":"User","secret":false,"value":"ann@x.test"}]""";
            var conn = Sql($"INSERT INTO connections (name, store_key, kind, fields, created_at, updated_at) VALUES ('{name} login', 'mb-{name}', 'email', '{fields}', 't', 't')");
            return Sql($"INSERT INTO email_integrations (name, connection_id, enabled_all, created_at, updated_at) VALUES ('{name}', {conn}, 0, '2026-01-01', '2026-01-01')");
        }

        private static (string Table, string Column, string Team) LinkTable(string sort) => sort switch
        {
            "cli" => ("integration_teams", "integration_id", "team_id"),
            "mcp" => ("mcp_server_teams", "server_id", "team_id"),
            "api" or "website" => ("api_teams", "api_id", "team_id"),
            _ => ("email_integration_teams", "email_id", "team_id"),
        };

        public void Link(string sort, long id, long teamId)
        {
            var (table, column, team) = LinkTable(sort);
            Sql($"INSERT INTO {table} ({column}, {team}) VALUES ({id}, {teamId})");
        }

        public bool IsLinked(string sort, long id, long teamId)
        {
            var (table, column, team) = LinkTable(sort);
            return Scalar($"SELECT count(*) FROM {table} WHERE {column} = {id} AND {team} = {teamId}") > 0;
        }

        public Task<IReadOnlyList<ReadyItem>> Items(long teamId) => Engine.ReadyChecklistAsync(teamId, Ct);

        public async Task<List<ReadyItem>> LinkItems(long teamId) => [.. (await Items(teamId)).Where(i => i.Kind == "notLinked" && i.Link is not null)];

        public long Audited(string method) => Scalar($"SELECT count(*) FROM audit_log WHERE method = '{method}'");
    }

    private async Task<Pc> NewPc(string name, bool integrations = true, bool programs = false)
    {
        var root = Path.Combine(_dir, name);
        Directory.CreateDirectory(root);
        var db = new TempDb(pooled: true);
        var engine = new BusEngine(new BusStore(db.ConnectionString) { AppDataRoot = root }, new ScriptedRunner(),
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false, Log = _logLines.Enqueue }) { DrainPoll = TimeSpan.FromMilliseconds(10) };
        engine.Audit = new AuditLog(db.ConnectionString);
        var pc = new Pc { Root = root, Db = db, Engine = engine };
        engine.DependencyProbe = pc.Probe;
        if (integrations)
        {
            var service = new IntegrationService(db.ConnectionString, engine);
            engine.Integrations = service;
            _later.Add(new Disposer(() => service.DisposeAsync().AsTask().GetAwaiter().GetResult()));
        }
        if (programs)
        {
            pc.Conns = new Yawble.Core.Connections.ConnectionService(new Yawble.Core.Tests.Connections.MemoryCredentialStore(), db.ConnectionString, log: _ => { });
            pc.Programs = new HostTaskService(db.ConnectionString, new HostGit(Path.Combine(root, "empty.gitconfig")), (_, _) => null, _ => Path.Combine(root, "docs"),
                _ => System.Threading.Tasks.Task.CompletedTask, connections: pc.Conns);
            engine.Integrations!.HostTasks = new HostTaskRpc(pc.Programs, _ => []);
        }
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

    private static readonly Dictionary<string, string> Methods = new()
    {
        ["cli"] = "integrations.enable", ["mcp"] = "integrations.mcpEnable", ["api"] = "integrations.apiEnable",
        ["website"] = "integrations.apiEnable", ["email"] = "integrations.emailEnable",
    };

    /// <summary>A computer with Alpha offered one integration of each sort (named "sort-one"); the file of Alpha.</summary>
    private async Task<(Pc Pc, long Alpha, string File, Dictionary<string, long> Ids)> Original(bool integrations = true)
    {
        var pc = await NewPc("pc", integrations);
        var alpha = await pc.Engine.CreateTeamAsync("Alpha", ct: Ct);
        var ids = new Dictionary<string, long>();
        foreach (var s in Sorts)
        {
            ids[s] = pc.Add(s, $"{s}-one");
            pc.Link(s, ids[s], alpha);
        }
        return (pc, alpha, await Export(pc, alpha), ids);
    }

    private static string Key(string sort, long id) => $"{sort}:{id}";

    private static ImportLinking Choose(params (string Sort, long Id)[] picks) =>
        new([.. picks.Select(p => new LinkChoice(Key(p.Sort, p.Id), p.Id, false))]);

    // ---- each type links when chosen

    [Theory]
    [InlineData("cli")]
    [InlineData("mcp")]
    [InlineData("api")]
    [InlineData("website")]
    [InlineData("email")]
    public async Task AChosenEntry_IsLinkedToTheCopy_WithTheAuditEntryOfLinkingByHand(string sort)
    {
        var (pc, alpha, file, ids) = await Original();
        var before = pc.Audited(Methods[sort]);

        var copy = await pc.Engine.ImportTeamAsync(file, "Alpha copy", Ct, goAheadAnyway: true, asCopy: true, linking: Choose((sort, ids[sort])));

        Assert.True(pc.IsLinked(sort, ids[sort], copy.TeamId));
        Assert.True(pc.IsLinked(sort, ids[sort], alpha));
        Assert.Equal(before + 1, pc.Audited(Methods[sort]));
        var left = await pc.LinkItems(copy.TeamId);
        Assert.DoesNotContain(left, i => i.Link!["key"]!.GetValue<string>() == Key(sort, ids[sort]));
        Assert.Equal(4, left.Count);
        foreach (var other in Sorts.Where(s => s != sort)) Assert.False(pc.IsLinked(other, ids[other], copy.TeamId));
    }

    [Fact]
    public async Task ANormalImport_AlsoLinks()
    {
        var (pc, _, file, ids) = await Original();
        var other = await NewPc("other");
        var mcp = other.Add("mcp", "mcp-one");

        var imported = await other.Engine.ImportTeamAsync(file, null, Ct, goAheadAnyway: true, linking: new ImportLinking([new LinkChoice(Key("mcp", ids["mcp"]), mcp, false)]));

        Assert.True(other.IsLinked("mcp", mcp, imported.TeamId));
        Assert.Equal(1, other.Audited("integrations.mcpEnable"));
    }

    [Fact]
    public async Task NothingChosen_NothingIsLinked_AndEachEntryIsOneItemInTheBox_NotTwo()
    {
        var (pc, _, file, ids) = await Original();

        var copy = await pc.Engine.ImportTeamAsync(file, "Alpha copy", Ct, goAheadAnyway: true, asCopy: true, linking: ImportLinking.None);

        foreach (var s in Sorts) Assert.False(pc.IsLinked(s, ids[s], copy.TeamId));
        var items = await pc.LinkItems(copy.TeamId);
        Assert.Equal(5, items.Count);
        Assert.Equal(5, (await pc.Items(copy.TeamId)).Count(i => i.Kind == "notLinked")); // none from the comparison of the original as well
        Assert.Equal(items.Count, items.Select(i => i.Link!["key"]!.GetValue<string>()).Distinct().Count());
        Assert.All(items, i => Assert.Equal(i.Link!["type"]!.GetValue<string>() == "cli" ? "choose" : "suggested", i.Link!["state"]!.GetValue<string>())); // a command signs in by itself: its account is not known
        Assert.Equal(Sorts.Order(), items.Select(i => i.Link!["type"]!.GetValue<string>()).Order());
    }

    [Fact]
    public async Task WithoutALinkingArgument_AnImportListsAndLinksNothing()
    {
        var (pc, _, file, _) = await Original();

        var copy = await pc.Engine.ImportTeamAsync(file, "Alpha copy", Ct, goAheadAnyway: true, asCopy: true);

        Assert.Empty(await pc.LinkItems(copy.TeamId));
        Assert.Equal(5, (await pc.Items(copy.TeamId)).Count(i => i.Kind == "notLinked")); // the comparison of the original, as before
    }

    // ---- refused before anything is imported

    [Fact]
    public async Task ATargetThatIsNotACandidate_IsRefused_AndNothingIsImported()
    {
        var (pc, _, file, ids) = await Original();
        var teams = (await pc.Engine.TeamsAsync(Ct)).Count;

        var gone = await Assert.ThrowsAsync<BusRefusal>(() => pc.Engine.ImportTeamAsync(file, "Alpha copy", Ct, goAheadAnyway: true, asCopy: true,
            linking: new ImportLinking([new LinkChoice(Key("cli", ids["cli"]), 9999, false)])));
        Assert.Equal("bad_link", gone.Code);
        var unknown = await Assert.ThrowsAsync<BusRefusal>(() => pc.Engine.ImportTeamAsync(file, "Alpha copy", Ct, goAheadAnyway: true, asCopy: true,
            linking: new ImportLinking([new LinkChoice("cli:777", ids["cli"], false)])));
        Assert.Equal("bad_link", unknown.Code);
        var twice = await Assert.ThrowsAsync<BusRefusal>(() => pc.Engine.ImportTeamAsync(file, "Alpha copy", Ct, goAheadAnyway: true, asCopy: true,
            linking: new ImportLinking([new LinkChoice(Key("cli", ids["cli"]), ids["cli"], false), new LinkChoice(Key("cli", ids["cli"]), ids["cli"], false)])));
        Assert.Equal("bad_link", twice.Code);
        // another sort's row with the same number is no candidate for this entry either
        pc.Sql("DELETE FROM integration_teams");
        pc.Sql("DELETE FROM integrations");
        var removed = await Assert.ThrowsAsync<BusRefusal>(() => pc.Engine.ImportTeamAsync(file, "Alpha copy", Ct, goAheadAnyway: true, asCopy: true, linking: Choose(("cli", ids["cli"]))));
        Assert.Equal("bad_link", removed.Code);

        Assert.Equal(teams, (await pc.Engine.TeamsAsync(Ct)).Count);
    }

    [Fact]
    public async Task StartingAnImportRefusesABadChoiceAtOnce()
    {
        var (pc, _, file, ids) = await Original();
        var refusal = Assert.Throws<BusRefusal>(() => pc.Engine.StartImport(file, "Alpha copy", true, null, null, true, new ImportLinking([new LinkChoice(Key("mcp", ids["mcp"]), 9999, false)])));
        Assert.Equal("bad_link", refusal.Code);
    }

    // ---- a link that fails

    [Fact]
    public async Task ALinkThatFails_LeavesTheTeamImportedAndTheOtherLinksMade_AndItsItemSaysWhy()
    {
        var (pc, _, file, ids) = await Original();
        pc.Sql("CREATE TRIGGER no_mcp_links BEFORE INSERT ON mcp_server_teams BEGIN SELECT RAISE(ABORT, 'blocked on purpose'); END");

        var copy = await pc.Engine.ImportTeamAsync(file, "Alpha copy", Ct, goAheadAnyway: true, asCopy: true, linking: Choose(("cli", ids["cli"]), ("mcp", ids["mcp"]), ("api", ids["api"])));

        Assert.True(pc.IsLinked("cli", ids["cli"], copy.TeamId));
        Assert.True(pc.IsLinked("api", ids["api"], copy.TeamId));
        Assert.False(pc.IsLinked("mcp", ids["mcp"], copy.TeamId));
        var items = await pc.LinkItems(copy.TeamId);
        var failed = items.Single(i => i.Link!["key"]!.GetValue<string>() == Key("mcp", ids["mcp"]));
        Assert.Contains("could not be linked", failed.Fails);
        Assert.Contains("blocked on purpose", failed.Fails);
        Assert.Equal(3, items.Count); // the failed one, and website and email left for later
        // a refusal is audited as a refused link by hand is (the method and the integration's name), not left out
        Assert.Equal(1, pc.Scalar("SELECT count(*) FROM audit_log WHERE method = 'integrations.mcpEnable' AND outcome LIKE 'refused%blocked on purpose%'"));
        Assert.Equal(0, pc.Scalar("SELECT count(*) FROM audit_log WHERE method = 'integrations.mcpEnable' AND outcome = 'done'"));
    }

    [Fact]
    public async Task WhenIntegrationsAreNotAvailable_EveryChosenLinkFailsWithItsItem_AndTheTeamIsImported()
    {
        var (pc, _, file, ids) = await Original(integrations: false);

        var copy = await pc.Engine.ImportTeamAsync(file, "Alpha copy", Ct, goAheadAnyway: true, asCopy: true, linking: Choose(("cli", ids["cli"])));

        Assert.NotEqual(0, copy.TeamId);
        Assert.False(pc.IsLinked("cli", ids["cli"], copy.TeamId));
        Assert.Contains("not available", (await pc.LinkItems(copy.TeamId)).Single(i => i.Link!["key"]!.GetValue<string>() == Key("cli", ids["cli"])).Fails);
    }

    [Theory]
    [InlineData("io")]
    [InlineData("store")]
    [InlineData("access")]
    public async Task WhenTheCredentialStoreFailsAtTheImport_TheListIsWritten_TheChosenLinkIsMade_AndALaterReadIsRight(string how)
    {
        var pc = await NewPc("pc");
        var alpha = await pc.Engine.CreateTeamAsync("Alpha", ct: Ct);
        var conn = pc.Sql("INSERT INTO connections (name, store_key, kind, fields, created_at, updated_at) VALUES ('Release keys', 'k1', 'secret', '[{\"key\":\"token\",\"label\":\"Token\",\"secret\":true}]', 't', 't')");
        pc.AddProgram(alpha, "build", "[" + Pc.Binding("GH_TOKEN", conn, "Release keys") + "]");
        var (cli, mcp) = (pc.Add("cli", "cli-one"), pc.Add("mcp", "mcp-one"));
        pc.Link("cli", cli, alpha);
        pc.Link("mcp", mcp, alpha);
        var file = await Export(pc, alpha);
        pc.Probe.StoreFails = _ => FakeDependencyProbe.StoreFailure(how);

        var copy = await pc.Engine.ImportTeamAsync(file, "Alpha copy", Ct, goAheadAnyway: true, asCopy: true, linking: Choose(("cli", cli)));

        Assert.Multiple(
            () => Assert.True(pc.IsLinked("cli", cli, copy.TeamId), "the chosen link was not made"),
            () => Assert.True(pc.Scalar($"SELECT count(*) FROM team_ready_items WHERE team_id = {copy.TeamId}") > 0, "no list was written"));
        var items = await pc.Items(copy.TeamId);
        var unknown = Assert.Single(items, i => i.Kind == "secret" && i.Name == "Release keys");
        Assert.Equal("This could not be checked now", unknown.Fails);
        Assert.True(unknown.ToJson()["unchecked"]!.GetValue<bool>());
        Assert.Contains(items, i => i.Kind == "programWaiting" && i.Name == "build");
        Assert.Equal([Key("mcp", mcp)], (await pc.LinkItems(copy.TeamId)).Select(i => i.Link!["key"]!.GetValue<string>())); // left for later
        Assert.DoesNotContain(_logLines, l => l.Contains("checklist was not written", StringComparison.Ordinal));

        pc.Probe.StoreFails = null;
        var known = Assert.Single(await pc.Items(copy.TeamId), i => i.Kind == "secret" && i.Name == "Release keys");
        Assert.Equal("calls through the Connection Release keys fail", known.Fails);
        Assert.False(known.ToJson().ContainsKey("unchecked"));
        pc.Probe.Connections.Add((copy.TeamId, "Release keys"));
        Assert.DoesNotContain(await pc.Items(copy.TeamId), i => i.Kind == "secret");
    }

    // ---- teams.readyLink

    [Fact]
    public async Task ReadyLink_LinksALaterItem_AndTheItemClears()
    {
        var (pc, _, file, ids) = await Original();
        var copy = await pc.Engine.ImportTeamAsync(file, "Alpha copy", Ct, goAheadAnyway: true, asCopy: true, linking: ImportLinking.None);

        await pc.Engine.ReadyLinkAsync(copy.TeamId, Key("email", ids["email"]), ids["email"], false, Ct);

        Assert.True(pc.IsLinked("email", ids["email"], copy.TeamId));
        Assert.Equal(1, pc.Audited("integrations.emailEnable"));
        Assert.DoesNotContain(await pc.LinkItems(copy.TeamId), i => i.Link!["key"]!.GetValue<string>() == Key("email", ids["email"]));
        Assert.Equal(4, (await pc.LinkItems(copy.TeamId)).Count);
    }

    [Fact]
    public async Task ReadyLink_RefusesWhatIsNotACandidateNow_AndAKeyWithNoItem()
    {
        var (pc, _, file, ids) = await Original();
        var copy = await pc.Engine.ImportTeamAsync(file, "Alpha copy", Ct, goAheadAnyway: true, asCopy: true, linking: ImportLinking.None);

        var notCandidate = await Assert.ThrowsAsync<BusRefusal>(() => pc.Engine.ReadyLinkAsync(copy.TeamId, Key("cli", ids["cli"]), 9999, false, Ct));
        Assert.Equal("bad_link", notCandidate.Code);
        var noItem = await Assert.ThrowsAsync<BusRefusal>(() => pc.Engine.ReadyLinkAsync(copy.TeamId, "cli:777", ids["cli"], false, Ct));
        Assert.Equal("no_such_item", noItem.Code);
        Assert.False(pc.IsLinked("cli", ids["cli"], copy.TeamId));
        Assert.Equal(5, (await pc.LinkItems(copy.TeamId)).Count);

        // the candidate went away since the preview
        pc.Sql("DELETE FROM mcp_server_teams");
        pc.Sql("DELETE FROM mcp_servers");
        var gone = await Assert.ThrowsAsync<BusRefusal>(() => pc.Engine.ReadyLinkAsync(copy.TeamId, Key("mcp", ids["mcp"]), ids["mcp"], false, Ct));
        Assert.Equal("bad_link", gone.Code);
    }

    [Fact]
    public async Task AnItem_ClearsWhenLinkedByHand_OrOnForEveryTeam()
    {
        var (pc, _, file, ids) = await Original();
        var copy = await pc.Engine.ImportTeamAsync(file, "Alpha copy", Ct, goAheadAnyway: true, asCopy: true, linking: ImportLinking.None);

        pc.Link("api", ids["api"], copy.TeamId);
        pc.Sql($"UPDATE integrations SET enabled_all = 1 WHERE id = {ids["cli"]}");

        var keys = (await pc.LinkItems(copy.TeamId)).Select(i => i.Link!["key"]!.GetValue<string>()).Order().ToList();
        Assert.Equal([Key("email", ids["email"]), Key("mcp", ids["mcp"]), Key("website", ids["website"])], keys);
    }

    // ---- a missing Connection and a valid choice

    private async Task<(Pc Source, Pc Target, string File, long SourceConnection)> WithProgram()
    {
        var source = await NewPc("source");
        var team = await source.Engine.CreateTeamAsync("Alpha", ct: Ct);
        var conn = source.Sql("INSERT INTO connections (name, store_key, kind, fields, created_at, updated_at) VALUES ('Release keys', 'k1', 'secret', '[{\"key\":\"token\",\"label\":\"Token\",\"secret\":true}]', 't', 't')");
        source.Sql($"INSERT INTO host_tasks (team_id, name, repo, program, args, workdir, timeout_s, env_names, watch, pin_mode, created_at, updated_at, env_from_connections) VALUES ({team}, 'build', '', 'tool', '[]', '', 60, '[]', '[]', 'files', 't', 't', '[{{\"name\":\"GH_TOKEN\",\"connectionId\":\"{conn}\",\"field\":\"token\",\"connectionName\":\"Release keys\"}}]')");
        var file = await Export(source, team);
        var target = await NewPc("target");
        target.Probe.WithProgram("tool", "/bin/tool");
        target.Probe.InstalledClis.Add("claude");
        target.Probe.SignedInClis.Add("claude");
        target.Sql("INSERT INTO connections (name, store_key, kind, fields, created_at, updated_at) VALUES ('Team keys', 'k2', 'secret', '[{\"key\":\"token\",\"label\":\"Token\",\"secret\":true}]', 't', 't')");
        return (source, target, file, conn);
    }

    [Fact]
    public async Task AMissingConnection_WithAValidChoice_DoesNotRefuseTheImport_ButWithoutOneOrWithABadOneItDoes()
    {
        var (_, target, file, sourceConn) = await WithProgram();
        var key = Key("connection", sourceConn);
        var candidate = target.Scalar("SELECT id FROM connections WHERE name = 'Team keys'");

        var without = await Assert.ThrowsAsync<BusRefusal>(() => target.Engine.ImportTeamAsync(file, "Alpha", Ct, linking: ImportLinking.None));
        Assert.Equal(TeamDependencyCheck.MissingCode, without.Code);
        var bad = await Assert.ThrowsAsync<BusRefusal>(() => target.Engine.ImportTeamAsync(file, "Alpha", Ct, linking: new ImportLinking([new LinkChoice(key, candidate + 50, false)])));
        Assert.Equal("bad_link", bad.Code);

        var imported = await target.Engine.ImportTeamAsync(file, "Alpha", Ct, linking: new ImportLinking([new LinkChoice(key, candidate, false)]));
        Assert.NotEqual(0, imported.TeamId);
    }

    [Fact]
    public async Task AConnectionLeftForLater_IsAnItemOnce_AndAMissingOtherThingStillRefuses()
    {
        var (_, target, file, sourceConn) = await WithProgram();
        target.Probe.Connections.Add((1, "Release keys")); // the team will be number 1 here

        var imported = await target.Engine.ImportTeamAsync(file, "Alpha", Ct, goAheadAnyway: true, linking: ImportLinking.None);

        var items = await target.LinkItems(imported.TeamId);
        Assert.Equal([Key("connection", sourceConn)], items.Select(i => i.Link!["key"]!.GetValue<string>()));
        Assert.Equal("Release keys", items[0].Name);
        // an unrelated missing program still refuses even with a valid choice
        var other = await NewPc("other");
        other.Sql("INSERT INTO connections (name, store_key, kind, fields, created_at, updated_at) VALUES ('Team keys', 'k3', 'secret', '[]', 't', 't')");
        var refused = await Assert.ThrowsAsync<BusRefusal>(() => other.Engine.ImportTeamAsync(file, "Alpha", Ct,
            linking: new ImportLinking([new LinkChoice(Key("connection", sourceConn), other.Scalar("SELECT id FROM connections"), false)])));
        Assert.Equal(TeamDependencyCheck.MissingCode, refused.Code);
        Assert.Contains("build", refused.Message);
    }

    [Fact]
    public async Task AConnectionChoice_GoesThroughTheProgramEdit_AndFailsIntoAnItemWhenProgramsCannotBeEdited()
    {
        var (_, target, file, sourceConn) = await WithProgram();
        var candidate = target.Scalar("SELECT id FROM connections WHERE name = 'Team keys'");
        target.Probe.Connections.Add((1, "Release keys")); // the team will be number 1 here

        var imported = await target.Engine.ImportTeamAsync(file, "Alpha", Ct, linking: new ImportLinking([new LinkChoice(Key("connection", sourceConn), candidate, true)]));

        // this computer has no program service in the test: the team is imported and the item says why
        var item = Assert.Single(await target.LinkItems(imported.TeamId));
        Assert.Contains("could not be linked", item.Fails);
    }

    // ---- a program's Connections: the number in a file means nothing here

    /// <summary>A file of team Alpha whose program "build" reads each given Connection (variable VAR0, VAR1, ...), as numbered on the source.</summary>
    private async Task<(string File, Dictionary<string, long> Ids)> ProgramFile(params string[] connections)
    {
        var source = await NewPc("source-" + Guid.NewGuid().ToString("N")[..6]);
        var team = await source.Engine.CreateTeamAsync("Alpha", ct: Ct);
        var ids = new Dictionary<string, long>();
        var bindings = new List<string>();
        for (var i = 0; i < connections.Length; i++)
        {
            ids[connections[i]] = source.Sql($"INSERT INTO connections (name, store_key, kind, fields, created_at, updated_at) VALUES ('{connections[i]}', 'k-{i}', 'secret', '[{{\"key\":\"token\",\"label\":\"Token\",\"secret\":true}}]', 't', 't')");
            bindings.Add(Pc.Binding("VAR" + i, ids[connections[i]], connections[i]));
        }
        source.AddProgram(team, "build", "[" + string.Join(",", bindings) + "]");
        return (await Export(source, team), ids);
    }

    private static ImportLinking Picks(params (long SourceId, long Target)[] picks) =>
        new([.. picks.Select(p => new LinkChoice(Key("connection", p.SourceId), p.Target, false))]);

    private static void AssertOpen(EnvBinding b, string connectionName)
    {
        Assert.True(b.IsOpen);
        Assert.Equal(("", connectionName, "token"), (b.ConnectionId, b.ConnectionName, b.Field));
    }

    [Fact]
    public async Task ANormalImport_LeavesTheBindingOpen_WhenItsNumberIsAnotherConnectionHere()
    {
        var (file, ids) = await ProgramFile("Release keys");
        var target = await NewPc("target", programs: true);
        var unrelated = target.NewConnection("Other keys");
        Assert.Equal(ids["Release keys"], unrelated); // the file's number is a different Connection here

        var imported = await target.Engine.ImportTeamAsync(file, "Alpha", Ct, goAheadAnyway: true, linking: ImportLinking.None);

        var binding = Assert.Single(target.Bindings(imported.TeamId, "build"));
        AssertOpen(binding, "Release keys");
        // at run time: a clear refusal, and the unrelated Connection's secret is not read
        var (values, problems) = TaskProcess.ReadBindings([binding], target.Conns);
        Assert.Empty(values);
        Assert.Contains("no Connection is chosen", Assert.Single(problems));
        var def = target.Programs!.Store.Task(imported.TeamId, "build")!.Def;
        Assert.Throws<ArgumentException>(() => HostTaskRules.ValidateBindings(def, target.Conns));
        // the other readers of the number do not fail, and do not list the unrelated Connection
        using var store = target.Db.OpenStore();
        Assert.DoesNotContain("Other keys", store.TeamSecretsManifest(imported.TeamId).Connections.Select(c => c.Name));
        Assert.DoesNotContain("Other keys", store.TeamReadWebRisks(imported.TeamId).Connections);
        // the program's edit screen data says so
        using var window = Actor.Use(Actor.Window);
        var list = (JsonObject)(await target.Engine.Integrations!.HostTasks!.DispatchAsync("tasks.list", new JsonObject { ["teamId"] = imported.TeamId }, Ct))!;
        var shown = list["tasks"]![0]!["def"]!["envFromConnections"]![0]!;
        Assert.True(shown["open"]!.GetValue<bool>());
        Assert.Contains("no Connection is chosen", shown["openReason"]!.GetValue<string>());
    }

    [Fact]
    public async Task ASameNumberAndName_WithNoOriginalTeamHere_IsStillOpen()
    {
        var (file, ids) = await ProgramFile("Release keys");
        var target = await NewPc("target", programs: true);
        Assert.Equal(ids["Release keys"], target.NewConnection("Release keys")); // the very same number and name

        var imported = await target.Engine.ImportTeamAsync(file, "Alpha", Ct, goAheadAnyway: true, linking: ImportLinking.None);

        AssertOpen(Assert.Single(target.Bindings(imported.TeamId, "build")), "Release keys");
    }

    [Fact]
    public async Task ACopy_KeepsTheBindingTheOriginalHasNow_AndReadsItsSecret()
    {
        var pc = await NewPc("pc", programs: true);
        var conn = pc.NewConnection("Release keys");
        var alpha = await pc.Engine.CreateTeamAsync("Alpha", ct: Ct);
        pc.AddProgram(alpha, "build", "[" + Pc.Binding("GH", conn, "Release keys") + "]");

        var copy = await pc.Engine.ImportTeamAsync(await Export(pc, alpha), "Alpha copy", Ct, goAheadAnyway: true, asCopy: true, linking: ImportLinking.None);

        var binding = Assert.Single(pc.Bindings(copy.TeamId, "build"));
        Assert.Equal(conn.ToString(), binding.ConnectionId);
        var (values, problems) = TaskProcess.ReadBindings([binding], pc.Conns);
        Assert.Empty(problems);
        Assert.Equal(Pc.Secret, values["GH"]);
    }

    [Fact]
    public async Task ACopy_AfterTheOriginalsBindingWasChanged_IsOpen()
    {
        var pc = await NewPc("pc", programs: true);
        var conn = pc.NewConnection("Release keys");
        var other = pc.NewConnection("Team keys");
        var alpha = await pc.Engine.CreateTeamAsync("Alpha", ct: Ct);
        pc.AddProgram(alpha, "build", "[" + Pc.Binding("GH", conn, "Release keys") + "]");
        var file = await Export(pc, alpha);
        pc.Sql($"UPDATE host_tasks SET env_from_connections = '[{Pc.Binding("GH", other, "Team keys")}]' WHERE team_id = {alpha}");

        var copy = await pc.Engine.ImportTeamAsync(file, "Alpha copy", Ct, goAheadAnyway: true, asCopy: true, linking: ImportLinking.None);

        AssertOpen(Assert.Single(pc.Bindings(copy.TeamId, "build")), "Release keys");
        Assert.Equal(other.ToString(), Assert.Single(pc.Bindings(alpha, "build")).ConnectionId); // the original is untouched
    }

    [Fact]
    public async Task AMove_LeavesTheBindingOpen()
    {
        var (file, ids) = await ProgramFile("Release keys");
        var target = await NewPc("target", programs: true);
        Assert.Equal(ids["Release keys"], target.NewConnection("Other keys"));

        // as the move's target imports it: with the move's secrets setting, without waiting for anything
        var moved = await target.Engine.ImportTeamAsync(file, "Alpha", Ct, new ImportSecrets(WithoutSecrets: true, Via: TeamSecrets.ViaMove), goAheadAnyway: true);

        AssertOpen(Assert.Single(target.Bindings(moved.TeamId, "build")), "Release keys");
    }

    // ---- linking a program's Connections

    [Fact]
    public async Task AProgramThatReadsTwoConnections_CanBeLinkedOneAtATime()
    {
        var (file, ids) = await ProgramFile("Keys one", "Keys two");
        var target = await NewPc("target", programs: true);
        var t1 = target.NewConnection("Target one");
        var t2 = target.NewConnection("Target two");
        target.Probe.Connections.Add((1, "Keys one")); // the team will be number 1 here; the box does not list them as not working
        target.Probe.Connections.Add((1, "Keys two"));

        var imported = await target.Engine.ImportTeamAsync(file, "Alpha", Ct, goAheadAnyway: true, linking: Picks((ids["Keys one"], t1)));

        var after = target.Bindings(imported.TeamId, "build");
        Assert.Equal((t1.ToString(), "Target one"), (after.Single(b => b.Name == "VAR0").ConnectionId, after.Single(b => b.Name == "VAR0").ConnectionName));
        AssertOpen(after.Single(b => b.Name == "VAR1"), "Keys two");
        var left = Assert.Single(await target.LinkItems(imported.TeamId));
        Assert.Equal(Key("connection", ids["Keys two"]), left.Link!["key"]!.GetValue<string>());
        // a run now: the open one refuses with its reason, the linked one does not
        var (partial, refused) = TaskProcess.ReadBindings(after, target.Conns);
        Assert.Contains("VAR1", Assert.Single(refused));
        Assert.Equal("VAR0", Assert.Single(partial).Key);

        await target.Engine.ReadyLinkAsync(imported.TeamId, Key("connection", ids["Keys two"]), t2, false, Ct);

        Assert.All(target.Bindings(imported.TeamId, "build"), b => Assert.False(b.IsOpen));
        Assert.Empty(TaskProcess.ReadBindings(target.Bindings(imported.TeamId, "build"), target.Conns).Problems); // resolved: the run reads both
        Assert.Empty(await target.LinkItems(imported.TeamId));
        Assert.Equal(2, target.Scalar("SELECT count(*) FROM audit_log WHERE method = 'tasks.save' AND outcome = 'done'"));
    }

    [Fact]
    public async Task Choices_DoNotChain_WhenAChosenConnectionHasTheNameOfAnotherEntry()
    {
        var (file, ids) = await ProgramFile("Alpha keys", "Beta keys");
        var target = await NewPc("target", programs: true);
        var named = target.NewConnection("Beta keys"); // entry "Alpha keys" is linked to a Connection that is called like entry "Beta keys"
        var gamma = target.NewConnection("Gamma keys");

        var imported = await target.Engine.ImportTeamAsync(file, "Alpha", Ct, goAheadAnyway: true, linking: Picks((ids["Alpha keys"], named), (ids["Beta keys"], gamma)));

        var bindings = target.Bindings(imported.TeamId, "build");
        Assert.Equal(named.ToString(), bindings.Single(b => b.Name == "VAR0").ConnectionId);
        Assert.Equal(gamma.ToString(), bindings.Single(b => b.Name == "VAR1").ConnectionId);
        Assert.Empty(await target.LinkItems(imported.TeamId));

        // the same through the Ready box, one choice after the other
        var again = await target.Engine.ImportTeamAsync(file, "Alpha again", Ct, goAheadAnyway: true, asCopy: true, linking: ImportLinking.None);
        await target.Engine.ReadyLinkAsync(again.TeamId, Key("connection", ids["Alpha keys"]), named, false, Ct);
        await target.Engine.ReadyLinkAsync(again.TeamId, Key("connection", ids["Beta keys"]), gamma, false, Ct);
        var later = target.Bindings(again.TeamId, "build");
        Assert.Equal(named.ToString(), later.Single(b => b.Name == "VAR0").ConnectionId);
        Assert.Equal(gamma.ToString(), later.Single(b => b.Name == "VAR1").ConnectionId);
    }

    [Fact]
    public async Task AnEntryNameThatWasCut_StillFindsItsPrograms_AndALinkWithNoProgramFailsWithAReason()
    {
        var longName = string.Join(' ', Enumerable.Repeat("release", 20)); // longer than an entry's name can be
        var (file, ids) = await ProgramFile(longName);
        var target = await NewPc("target", programs: true);
        var t1 = target.NewConnection("Target one");

        var imported = await target.Engine.ImportTeamAsync(file, "Alpha", Ct, goAheadAnyway: true, linking: Picks((ids[longName], t1)));

        Assert.Equal(t1.ToString(), Assert.Single(target.Bindings(imported.TeamId, "build")).ConnectionId);
        Assert.Empty(await target.LinkItems(imported.TeamId));

        // no program reads it any more: a failed link, not a silent success
        var later = await target.Engine.ImportTeamAsync(file, "Alpha later", Ct, goAheadAnyway: true, asCopy: true, linking: ImportLinking.None);
        target.Sql($"DELETE FROM host_tasks WHERE team_id = {later.TeamId}");
        var refusal = await Assert.ThrowsAsync<BusRefusal>(() => target.Engine.ReadyLinkAsync(later.TeamId, Key("connection", ids[longName]), t1, false, Ct));
        Assert.Equal("link_failed", refusal.Code);
        Assert.Contains("no program", refusal.Message);
    }

    [Fact]
    public async Task LinkingOneEntryOfAServiceDoesNotClearTheLaterItemOfTheOtherEntryOfThatService()
    {
        const string ann = "[{\"key\":\"username\",\"label\":\"User\",\"secret\":false,\"value\":\"ann@x.test\"}]";
        const string bob = "[{\"key\":\"username\",\"label\":\"User\",\"secret\":false,\"value\":\"bob@x.test\"}]";
        long Account(Pc pc, string name, string fields) =>
            pc.Sql($"INSERT INTO connections (name, store_key, kind, fields, created_at, updated_at) VALUES ('{name}', 'k-{name}', 'secret', '{fields}', 't', 't')");
        long Api(Pc pc, string name, long conn) =>
            pc.Sql($"INSERT INTO apis (name, base_url, kind, connection_id, enabled_all, created_at, updated_at) VALUES ('{name}', 'https://x.test', 'http', {conn}, 0, 't', 't')");

        var source = await NewPc("source");
        var team = await source.Engine.CreateTeamAsync("Alpha", ct: Ct);
        source.Link("api", Api(source, "Billing ann", Account(source, "Ann login", ann)), team);
        source.Link("api", Api(source, "Billing bob", Account(source, "Bob login", bob)), team);
        var file = await Export(source, team);
        var target = await NewPc("target");
        var annApi = Api(target, "Billing ann", Account(target, "Ann login", ann));
        var bobApi = Api(target, "Billing bob", Account(target, "Bob login", bob));
        var imported = await target.Engine.ImportTeamAsync(file, "Alpha", Ct, goAheadAnyway: true, linking: ImportLinking.None);
        var apiItems = async () => (await target.LinkItems(imported.TeamId)).Where(i => i.Link!["type"]!.GetValue<string>() == "api").Select(i => i.Name).Order().ToList();
        Assert.Equal(["Billing ann", "Billing bob"], await apiItems());

        target.Link("api", annApi, imported.TeamId); // by hand: ann's account

        Assert.Equal(["Billing bob"], await apiItems());
        target.Link("api", bobApi, imported.TeamId);
        Assert.Empty(await apiItems());
    }

    [Fact]
    public async Task AConnectionThatIsNotHere_IsListedOnce_ByItsLinkItem_WhichNamesTheProgram()
    {
        var (file, ids) = await ProgramFile("Release keys");
        var target = await NewPc("target", programs: true);

        var imported = await target.Engine.ImportTeamAsync(file, "Alpha", Ct, goAheadAnyway: true, linking: ImportLinking.None);

        // not on this computer at all: the link item, which can set it up, and no plain "enter the secret" beside it
        var shown = (await target.Items(imported.TeamId)).Where(i => i.Name == "Release keys").ToList();
        var only = Assert.Single(shown);
        Assert.Equal("notLinked", only.Kind);
        Assert.EndsWith("Without it the program build cannot run", only.Fails);
        // a Connection of that name is usable: the link item stays, as the binding is still open
        var here = target.NewConnection("Release keys");
        target.Probe.Connections.Add((imported.TeamId, "Release keys"));
        var items = (await target.Items(imported.TeamId)).Where(i => i.Name == "Release keys").ToList();
        var link = Assert.Single(items);
        Assert.Equal("notLinked", link.Kind);
        Assert.Equal(Key("connection", ids["Release keys"]), link.Link!["key"]!.GetValue<string>());
    }

    /// <summary>The app's own dependency check over this computer's Connections.</summary>
    private static DependencyProbe RealProbe(Pc pc)
    {
        Yawble.Core.Connections.ConnectionService connections = pc.Conns!;
        return new DependencyProbe(
            connectionExists: (_, name) => connections.Index().Any(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)),
            connectionState: (_, name, fields) => ConnectionReadiness.Of(connections, name, fields));
    }

    [Theory]
    [InlineData("Release keys")]
    [InlineData("Build keys")]
    public async Task AMissingConnectionSetUpFromTheBox_LeavesNoItem_AndTheProgramReadsIt(string setUpAs)
    {
        var (file, ids) = await ProgramFile("Release keys");
        var target = await NewPc("target", programs: true);
        target.Engine.DependencyProbe = RealProbe(target);
        var imported = await target.Engine.ImportTeamAsync(file, "Alpha", Ct, goAheadAnyway: true, linking: ImportLinking.None);
        async Task<List<ReadyItem>> Keys() => [.. (await target.Items(imported.TeamId)).Where(i => i.Name.EndsWith(" keys", StringComparison.Ordinal))];
        var item = Assert.Single(await Keys());
        Assert.Equal(("notLinked", "missing"), (item.Kind, item.Link!["state"]!.GetValue<string>()));
        Assert.Contains("the program build cannot run", item.Fails);

        var here = target.NewConnection(setUpAs);
        await target.Engine.ReadyLinkAsync(imported.TeamId, Key("connection", ids["Release keys"]), here, false, Ct);

        Assert.Empty(await Keys());
        var (values, problems) = TaskProcess.ReadBindings(target.Bindings(imported.TeamId, "build"), target.Conns);
        Assert.Empty(problems);
        Assert.Equal(Pc.Secret, values["VAR0"]);
    }

    [Fact]
    public async Task AConnectionThatIsHereWithoutItsValue_KeepsTheSecretItemOnly()
    {
        var (file, _) = await ProgramFile("Release keys");
        var target = await NewPc("target", programs: true);
        target.Engine.DependencyProbe = new DependencyProbe(connectionExists: (_, _) => true, connectionState: (_, _, _) => ConnectionState.NotWorking);

        var imported = await target.Engine.ImportTeamAsync(file, "Alpha", Ct, goAheadAnyway: true, linking: ImportLinking.None);

        Assert.Equal("secret", Assert.Single(await target.Items(imported.TeamId), i => i.Name == "Release keys").Kind);
    }
}
