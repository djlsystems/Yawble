using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Integrations;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// What a move that creates leaves for the person after <c>Apply</c>: the items to do (tied to the row's id, read again on each read, with the address
/// or command read from the row), the lines to know (the move notes), the one audit line, and a failure in any of it that never fails the move.
/// Two real engines and databases.
/// </summary>
public partial class TeamMoveReadyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string FieldValue = "region-value-marker-61";

    /// <summary>A program name no computer has, so the checklist never finds it.</summary>
    private const string MadeUpCli = "no-such-cli-xyz";

    /// <summary>A source team with a Connection (an open field with a value, a secret field), an API that uses it, an MCP server, a CLI and a program.</summary>
    private static async Task<MoveRig> Package(bool mcpHere = false)
    {
        var r = await MoveRig.Start(Ct);
        var twilio = r.SrcConn("Twilio", "secret", MoveRig.FieldsJson(("region", false, FieldValue), ("token", true, null)));
        r.SrcApi("Twilio", "https://api.twilio.com", twilio);
        r.SrcMcp("files", "my-tool-xyz", "[\"-y\",\"pkg\"]");
        r.SrcCli(MadeUpCli);
        r.Source("INSERT INTO host_tasks (team_id, name, repo, program, args, workdir, timeout_s, env_names, watch, pin_mode, command_line_only, created_at, updated_at) VALUES ($t, 'build', 'repo', 'dotnet', '[\"build\",\"-c\",\"Release\"]', '.', 60, '[]', '[]', 'files', 0, '2026-01-01', '2026-01-01')", ("$t", r.SourceTeam));
        if (mcpHere) r.Target($"INSERT INTO mcp_servers (name, command, args, transport, created_at, updated_at) VALUES ('files', 'my-tool-xyz', '[\"-y\",\"pkg\"]', 'stdio', {MoveRig.At})");
        r.TargetEngine.LinkCreator = r.Create;
        return r;
    }

    private static async Task<(CreatingImportResult Result, IReadOnlyList<ReadyItem> Items)> Move(MoveRig r)
    {
        var file = Path.Combine(r.Dir, Guid.NewGuid().ToString("N")[..8] + ".yawble-team");
        await r.SourceEngine.ExportTeamAsync(r.SourceTeam, file, Ct, ExportOptions.Essentials with { WithSetup = true }, null);
        var result = await r.TargetEngine.ImportCreatingAsync(file, "Arrived", MoveRig.MoveId, null, null, Ct);
        return (result, await r.TargetEngine.ReadyChecklistAsync(result.Import.TeamId, Ct));
    }

    private static JsonObject Json(ReadyItem i) => i.ToJson();

    [Fact]
    public async Task EachSortOfItem_IsWritten_WithTheRowsIdAndWhatItSaysNow_AndOneItemForOneThingToDo()
    {
        await using var r = await Package();
        var (result, items) = await Move(r);
        Assert.NotNull(result.Links);

        var connection = Assert.Single(items, i => i.Kind == "secret" && i.Subject == TeamReadyChecklist.MadeConnection);
        var c = Json(connection);
        Assert.Equal("connection", c["what"]!.GetValue<string>());
        Assert.Equal(result.Links!.Ids.Values.Intersect(result.Links.Created.Where(m => m.Type == "connection").Select(m => m.Id)).Single(), c["id"]!.GetValue<long>());
        var field = Assert.Single(c["fields"]!.AsArray());
        Assert.Equal(("token", true), (field!["key"]!.GetValue<string>(), field["secret"]!.GetValue<bool>()));
        var used = Assert.Single(c["usedBy"]!.AsArray())!;
        Assert.Equal(("api", "Twilio", "https://api.twilio.com"), (used["type"]!.GetValue<string>(), used["name"]!.GetValue<string>(), used["where"]!.GetValue<string>()));
        // the Connection has one item, though the arrival checklist could name it as well
        Assert.Single(items, i => i.Kind == "secret" && string.Equals(i.Name, "Twilio", StringComparison.OrdinalIgnoreCase));

        var mcp = Json(Assert.Single(items, i => i is { Kind: "notLinked", Subject: "mcp" }));
        Assert.Equal(("integration", "mcp", "my-tool-xyz -y pkg", false), (mcp["what"]!.GetValue<string>(), mcp["sort"]!.GetValue<string>(), mcp["commandLine"]!.GetValue<string>(), mcp["found"]!.GetValue<bool>()));
        Assert.Equal(["-y", "pkg"], mcp["args"]!.AsArray().Select(a => a!.GetValue<string>()));
        Assert.Contains("It would start: my-tool-xyz -y pkg", mcp["fails"]!.GetValue<string>());

        var cli = Json(Assert.Single(items, i => i is { Kind: "notLinked", Subject: "cli" }));
        Assert.Equal(("integration", "cli", MadeUpCli), (cli["what"]!.GetValue<string>(), cli["sort"]!.GetValue<string>(), cli["command"]!.GetValue<string>()));
        Assert.False(cli["found"]!.GetValue<bool>());

        var program = Json(Assert.Single(items, i => i.Kind == "programWaiting" && i.Subject == TeamReadyChecklist.AsksEachRun));
        Assert.Equal(("program", "dotnet build -c Release"), (program["what"]!.GetValue<string>(), program["command"]!.GetValue<string>()));

        // no value anywhere
        var all = string.Join('\n', items.Select(i => i.ToJson().ToJsonString()));
        Assert.DoesNotContain(FieldValue, all, StringComparison.Ordinal);
        File.WriteAllText(Path.Combine(Environment.GetEnvironmentVariable("YAWBLE_TEAM_DOCS") is { Length: > 0 } d && Directory.Exists(Path.Combine(d, "card3076")) ? Path.Combine(d, "card3076") : r.Dir, "ready-items-example.json"),
            new JsonArray([.. items.Select(i => (JsonNode?)i.ToJson())]).ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }

    [Fact]
    public async Task AnItem_EndsWhenTheTeamIsLinked_OrTheEntryIsOnForAllTeams_OrTheRowIsGone()
    {
        await using var r = await Package();
        var (result, items) = await Move(r);
        var team = result.Import.TeamId;
        var mcpId = result.Links!.Created.Single(m => m.Type == "mcp").Id;
        var cliId = result.Links.Created.Single(m => m.Type == "cli").Id;
        Assert.Equal(2, items.Count(i => i.Kind == "notLinked"));

        r.Target("INSERT INTO mcp_server_teams (server_id, team_id) VALUES ($i, $t)", ("$i", mcpId), ("$t", team));
        r.Target("UPDATE integrations SET enabled_all = 1 WHERE id = $i", ("$i", cliId));
        Assert.DoesNotContain(await r.TargetEngine.ReadyChecklistAsync(team, Ct), i => i.Kind == "notLinked");

        var program = items.Single(i => i.Kind == "programWaiting" && i.Subject == TeamReadyChecklist.AsksEachRun);
        r.Target("DELETE FROM host_tasks WHERE team_id = $t", ("$t", team));
        Assert.DoesNotContain(await r.TargetEngine.ReadyChecklistAsync(team, Ct), i => i.Name == program.Name && i.Kind == "programWaiting");
    }

    [Fact]
    public async Task TheConnectionItem_EndsWhenItsSecretIsStored_AndItsAddressIsReadFromTheRowWhole()
    {
        await using var r = await Package();
        var (result, items) = await Move(r);
        var team = result.Import.TeamId;
        var conns = r.TargetConnections;
        // this test store cannot list its keys, so the probe asks it for the stored values itself
        r.TargetEngine.ReadyChecklist.Probe = new DependencyProbe(connectionState: (_, name, fields) =>
            conns.List().FirstOrDefault(c => c.Name == name) is { } have && fields.All(f => conns.Secrets(have.Id).ContainsKey(f)) ? ConnectionState.Ready : ConnectionState.NotWorking);
        Assert.Contains(await r.TargetEngine.ReadyChecklistAsync(team, Ct), i => i.Subject == TeamReadyChecklist.MadeConnection);

        // the address is read at each read, whole
        var apiId = result.Links!.Created.Single(m => m.Type == "api").Id;
        var longPath = "https://api.twilio.com/" + new string('a', 5000);
        r.Target("UPDATE apis SET base_url = $u WHERE id = $i", ("$u", longPath), ("$i", apiId));
        var again = Json(Assert.Single(await r.TargetEngine.ReadyChecklistAsync(team, Ct), i => i.Subject == TeamReadyChecklist.MadeConnection));
        Assert.Equal(longPath, again["usedBy"]![0]!["where"]!.GetValue<string>());
        var mcpId = result.Links.Created.Single(m => m.Type == "mcp").Id;
        var longArg = new string('b', 5000);
        r.Target("UPDATE mcp_servers SET args = $a WHERE id = $i", ("$a", $"[\"{longArg}\"]"), ("$i", mcpId));
        var mcp = Json(Assert.Single(await r.TargetEngine.ReadyChecklistAsync(team, Ct), i => i is { Kind: "notLinked", Subject: "mcp" }));
        Assert.Equal("my-tool-xyz " + longArg, mcp["commandLine"]!.GetValue<string>());

        var id = result.Links.Created.Single(m => m.Type == "connection").Id;
        conns.Save(id, "Twilio", [new("region", "region", false, FieldValue), new("token", "token", true, null)], new Dictionary<string, string> { ["token"] = "token-value-marker-62" });
        Assert.DoesNotContain(await r.TargetEngine.ReadyChecklistAsync(team, Ct), i => i.Subject == TeamReadyChecklist.MadeConnection);
        Assert.NotEmpty(items);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACredentialStoreThatFails_KeepsTheItemsOfTheMove_AndTheListStillAnswers(bool io)
    {
        await using var r = await Package();
        var (result, items) = await Move(r);
        var team = result.Import.TeamId;
        var works = r.TargetEngine.ReadyChecklist.Probe;
        var asked = 0;
        r.TargetEngine.ReadyChecklist.Probe = new DependencyProbe(connectionState: (_, _, _) =>
        {
            asked++;
            throw io ? new IOException("the store's file is in use") : new Yawble.Core.Credentials.CredentialStoreException("the store is locked");
        });

        var now = await r.TargetEngine.ReadyChecklistAsync(team, Ct);

        Assert.True(asked > 0);
        Assert.Equal(items.Select(i => (i.Kind, i.Name, i.Subject)), now.Select(i => (i.Kind, i.Name, i.Subject)));
        Assert.Contains(now, i => i.Subject == TeamReadyChecklist.MadeConnection);

        // Once the store answers again, the item has its words and fields again.
        r.TargetEngine.ReadyChecklist.Probe = works;
        Assert.NotNull(Json(Assert.Single(await r.TargetEngine.ReadyChecklistAsync(team, Ct), i => i.Subject == TeamReadyChecklist.MadeConnection))["fields"]);
    }

    private const string NotChecked = "This could not be checked now", OpenLater = "open this page again later: it is checked each time the list is read";

    /// <summary>A move that leaves a Connection, a sign-in and an MCP server's variables to do, with a probe that asks nothing of the real computer.</summary>
    private static async Task<(MoveRig R, FakeDependencyProbe Probe)> StoreItems()
    {
        var r = await MoveRig.Start(Ct);
        r.SrcApi("Drive", "https://drive.example.com", r.SrcConn("Drive", "oauth", MoveRig.FieldsJson(("client_secret", true, null))));
        SeedShared3(r);
        r.TargetEngine.LinkCreator = r.Create;
        var probe = new FakeDependencyProbe();
        r.TargetEngine.ReadyChecklist.Probe = probe;
        return (r, probe);
    }

    private static readonly string[] StoreSubjects = [TeamReadyChecklist.MadeConnection, TeamReadyChecklist.MadeSignIn, TeamReadyChecklist.MadeMcpEnv];

    private static void AssertNotChecked(ReadyItem item)
    {
        var json = Json(item);
        Assert.Equal((NotChecked, OpenLater), (json["fails"]!.GetValue<string>(), json["fix"]!.GetValue<string>()));
        Assert.True(json["unchecked"]!.GetValue<bool>());
        Assert.DoesNotContain(FakeDependencyProbe.StoreFailureText, json.ToJsonString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("io")]
    [InlineData("store")]
    [InlineData("access")]
    public async Task WhileTheStoreFails_AMovesItemsSayTheyCouldNotBeChecked_AndTheirWordsAreBackWhenItAnswers(string how)
    {
        var (r, probe) = await StoreItems();
        await using var _ = r;
        var (result, before) = await Move(r);
        var team = result.Import.TeamId;

        probe.StoreFails = _ => FakeDependencyProbe.StoreFailure(how);
        for (var read = 0; read < 2; read++)
        {
            var now = await r.TargetEngine.ReadyChecklistAsync(team, Ct);
            Assert.Equal(before.Select(i => (i.Kind, i.Name, i.Subject)), now.Select(i => (i.Kind, i.Name, i.Subject)));
            foreach (var subject in StoreSubjects) Assert.Contains(now, i => i.Subject == subject);
            Assert.All(now.Where(i => StoreSubjects.Contains(i.Subject)), AssertNotChecked);
        }
        // The sentence is for the reader only: nothing of it is stored.
        Assert.All(r.TargetEngine.ReadyChecklist.Stored(team).Where(i => StoreSubjects.Contains(i.Subject)), i => Assert.Equal(("", ""), (i.Fails, i.Fix)));

        probe.StoreFails = null;
        var again = await r.TargetEngine.ReadyChecklistAsync(team, Ct);
        Assert.Equal(before.Select(i => Json(i).ToJsonString()), again.Select(i => Json(i).ToJsonString()));
        Assert.DoesNotContain(again, i => Json(i).ContainsKey("unchecked"));

        // What works now is off the list; the server still lacks a variable of its own.
        probe.Connections.Add((team, "Drive"));
        probe.Connections.Add((team, "Shared3"));
        var left = await r.TargetEngine.ReadyChecklistAsync(team, Ct);
        Assert.Equal([TeamReadyChecklist.MadeMcpEnv], left.Select(i => i.Subject).Where(s => StoreSubjects.Contains(s)));
    }

    [Theory]
    [InlineData("io")]
    [InlineData("store")]
    [InlineData("access")]
    public async Task AStoreThatFailsDuringTheMove_LosesNoItem(string how)
    {
        var (r, probe) = await StoreItems();
        await using var _ = r;
        probe.StoreFails = _ => FakeDependencyProbe.StoreFailure(how);
        var (result, items) = await Move(r);
        foreach (var subject in StoreSubjects) Assert.Contains(items, i => i.Subject == subject);
        Assert.All(items.Where(i => StoreSubjects.Contains(i.Subject)), AssertNotChecked);

        probe.StoreFails = null;
        var again = await r.TargetEngine.ReadyChecklistAsync(result.Import.TeamId, Ct);
        foreach (var subject in StoreSubjects) Assert.NotNull(Json(again.First(i => i.Subject == subject))["what"]);
    }

    /// <summary>A credential store with an existence check that throws as a locked store does while <see cref="Locked"/> is set.</summary>
    private sealed class LockableStore : Yawble.Core.Credentials.ICredentialStore, Yawble.Core.Ops.ICredentialIndex
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
        public Func<string, bool>? Locked { get; set; }
        public string Kind => "lockable";
        public string? Get(string key) => _values.GetValueOrDefault(key);
        public void Set(string key, string value) => _values[key] = value;
        public bool Delete(string key) => _values.Remove(key);
        public bool Has(string key) => Locked?.Invoke(key) == true ? throw new Yawble.Core.Credentials.CredentialStoreException("the store is locked") : _values.ContainsKey(key);
        public IReadOnlyList<string> KeysWithPrefix(string prefix) => [.. _values.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal))];
    }

    [Fact]
    public async Task ALockedRealStore_DuringAMove_LosesNoItem_AndTheConnectionItemHasItsFieldsWhenTheStoreAnswers()
    {
        await using var r = await Package();
        var store = new LockableStore();
        var connections = new Yawble.Core.Connections.ConnectionService(store, r.TargetDb.ConnectionString);
        var probe = new DependencyProbe(
            connectionExists: (_, name) => connections.Index().Any(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)),
            connectionState: (_, name, fields) => ConnectionReadiness.Of(connections, name, fields));
        r.TargetEngine.ReadyChecklist.Probe = probe;
        store.Locked = _ => true;

        var (result, items) = await Move(r);
        var team = result.Import.TeamId;

        var connection = Assert.Single(items, i => i.Subject == TeamReadyChecklist.MadeConnection);
        AssertNotChecked(connection);
        Assert.Equal(result.Links!.Created.Single(m => m.Type == "connection").Id, Json(connection)["id"]!.GetValue<long>());
        AssertNotChecked(Assert.Single(await r.TargetEngine.ReadyChecklistAsync(team, Ct), i => i.Subject == TeamReadyChecklist.MadeConnection));

        store.Locked = null;
        var open = Json(Assert.Single(await r.TargetEngine.ReadyChecklistAsync(team, Ct), i => i.Subject == TeamReadyChecklist.MadeConnection));
        Assert.Equal("token", Assert.Single(open["fields"]!.AsArray())!["key"]!.GetValue<string>());
        Assert.False(open.ContainsKey("unchecked"));

        connections.Save(result.Links.Created.Single(m => m.Type == "connection").Id, "Twilio", [new("region", "region", false, FieldValue), new("token", "token", true, null)],
            new Dictionary<string, string> { ["token"] = "token-value-marker-63" });
        Assert.DoesNotContain(await r.TargetEngine.ReadyChecklistAsync(team, Ct), i => i.Subject == TeamReadyChecklist.MadeConnection);
    }

    [Fact]
    public async Task ADatabaseErrorOnOneItem_SaysThatItCouldNotBeChecked_AndTheOthersKeepTheirWords()
    {
        await using var r = await Package();
        r.TargetEngine.ReadyChecklist.Probe = new FakeDependencyProbe();
        var (result, before) = await Move(r);
        var team = result.Import.TeamId;

        r.Target("ALTER TABLE host_task_approvals RENAME TO approvals_away");
        var now = await r.TargetEngine.ReadyChecklistAsync(team, Ct);
        AssertNotChecked(Assert.Single(now, i => i.Subject == TeamReadyChecklist.AsksEachRun));
        static IEnumerable<string> Others(IEnumerable<ReadyItem> items) => items.Where(i => i.Subject != TeamReadyChecklist.AsksEachRun).Select(i => Json(i).ToJsonString());
        Assert.Equal(Others(before), Others(now));

        r.Target("ALTER TABLE approvals_away RENAME TO host_task_approvals");
        Assert.Equal(before.Select(i => Json(i).ToJsonString()), (await r.TargetEngine.ReadyChecklistAsync(team, Ct)).Select(i => Json(i).ToJsonString()));
    }

    [Fact]
    public async Task ASignInToDoAgain_AndAnMcpServersOwnVariables_AreItemsOfTheirOwn_TiedToTheirRows()
    {
        await using var r = await MoveRig.Start(Ct);
        var drive = r.SrcConn("Drive", "oauth", MoveRig.FieldsJson(("client_secret", true, null)));
        r.SrcApi("Drive", "https://drive.example.com", drive);
        r.SrcMcp("search", "npx", "[\"search-mcp\"]", env: "[{\"name\":\"API_KEY\",\"secret\":true},{\"name\":\"REGION\",\"value\":\"" + FieldValue + "\",\"secret\":false}]");
        r.TargetEngine.LinkCreator = r.Create;
        var (result, items) = await Move(r);

        var signIn = Json(Assert.Single(items, i => i.Kind == "signIn"));
        Assert.Equal(("signIn", "Drive"), (signIn["what"]!.GetValue<string>(), signIn["name"]!.GetValue<string>()));
        Assert.Equal(result.Links!.Created.Single(m => m is { Type: "connection", Name: "Drive" }).Id, signIn["id"]!.GetValue<long>());
        Assert.Equal("https://drive.example.com", signIn["usedBy"]![0]!["where"]!.GetValue<string>());
        Assert.Contains("not signed in", signIn["fails"]!.GetValue<string>());
        Assert.DoesNotContain(items, i => i.Kind == "secret" && i.Subject is "connection" or "integrationToken");

        var env = Json(Assert.Single(items, i => i.Kind == "secret" && i.Subject == TeamReadyChecklist.MadeMcpEnv));
        Assert.Equal("mcpEnv", env["what"]!.GetValue<string>());
        Assert.Equal("npx search-mcp", env["where"]!.GetValue<string>());
        Assert.Equal(["API_KEY"], env["fields"]!.AsArray().Select(f => f!["key"]!.GetValue<string>()));
        Assert.DoesNotContain(FieldValue, env.ToJsonString(), StringComparison.Ordinal);
        File.WriteAllText(Path.Combine(Environment.GetEnvironmentVariable("YAWBLE_TEAM_DOCS") is { Length: > 0 } d && Directory.Exists(Path.Combine(d, "card3076")) ? Path.Combine(d, "card3076") : r.Dir, "ready-items-example2.json"),
            new JsonArray([.. items.Where(i => i.Kind == "signIn" || i.Subject == TeamReadyChecklist.MadeMcpEnv).Select(i => (JsonNode?)i.ToJson())]).ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }

    [Fact]
    public async Task AReusedMcpServer_GetsAnItemWithItsRowsCommand_AndALineThatItIsNotLinked()
    {
        await using var r = await Package(mcpHere: true);
        var (result, items) = await Move(r);
        Assert.Contains(result.Links!.Reused, m => m.Type == "mcp");
        var mcp = Json(Assert.Single(items, i => i is { Kind: "notLinked", Subject: "mcp" }));
        Assert.Equal("my-tool-xyz -y pkg", mcp["commandLine"]!.GetValue<string>());
        Assert.Contains(result.Import.Needs, l => l.Contains("files", StringComparison.Ordinal) && l.Contains("not linked to this team", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("mcp", false)]
    [InlineData("mcp", true)]
    [InlineData("cli", false)]
    [InlineData("cli", true)]
    public async Task AReusedServerOrCli_SaysWhetherItIsOnForAllTeams_OrNotLinked(string sort, bool forAll)
    {
        await using var r = await Package(mcpHere: sort == "mcp");
        if (sort == "cli") r.Target($"INSERT INTO integrations (kind, name, enabled_all, created_at, updated_at) VALUES ('cli', '{MadeUpCli}', 0, {MoveRig.At})");
        if (forAll) r.Target(sort == "mcp" ? "UPDATE mcp_servers SET enabled_all = 1" : "UPDATE integrations SET enabled_all = 1");
        var (result, items) = await Move(r);

        var name = sort == "mcp" ? "files" : MadeUpCli;
        Assert.Equal(forAll, Assert.Single(result.Links!.Reused, m => m.Type == sort).OnForAll);
        var line = Assert.Single(result.Import.Needs, l => l.Contains(name, StringComparison.Ordinal) && l.Contains("was reused", StringComparison.Ordinal));
        Assert.Equal(forAll, line.Contains("it is on for all teams on this computer", StringComparison.Ordinal));
        Assert.Equal(!forAll, line.Contains("it is not linked to this team", StringComparison.Ordinal));
        Assert.Equal(forAll ? 0 : 1, items.Count(i => i.Kind == "notLinked" && i.Subject == sort));
    }

    [Fact]
    public async Task AFailureInWritingTheItems_IsLoggedByName_AndNeverFailsTheMove_TheLinesAreStillThere()
    {
        await using var r = await Package(mcpHere: true);
        r.Target("CREATE TRIGGER no_items BEFORE INSERT ON team_ready_items BEGIN SELECT RAISE(ABORT, 'no'); END");
        var engine = r.TargetEngine;
        var file = Path.Combine(r.Dir, "x.yawble-team");
        await r.SourceEngine.ExportTeamAsync(r.SourceTeam, file, Ct, ExportOptions.Essentials with { WithSetup = true }, null);
        var result = await engine.ImportCreatingAsync(file, "Arrived", MoveRig.MoveId, null, null, Ct);
        Assert.NotNull(result.Links);
        Assert.Contains(result.Import.Needs, l => l.Contains("not linked to this team", StringComparison.Ordinal));
        Assert.Empty(await engine.ReadyChecklistAsync(result.Import.TeamId, Ct));
    }

    [Fact]
    public async Task TheCreation_WritesOneAuditLine_ByName_AndAPackageWithoutASetupJsonWritesNone()
    {
        await using var r = await Package(mcpHere: true);
        r.TargetEngine.Audit = new Yawble.Core.Provenance.AuditLog(r.TargetDb.ConnectionString);
        var (result, _) = await Move(r);
        var line = Assert.Single(AuditRows(r, "teams.moveCreated"));
        Assert.Equal($"created: Twilio, {MadeUpCli}, Twilio; reused: files", line.Outcome);
        Assert.Contains("team=Arrived", line.Target);
        Assert.DoesNotContain(FieldValue, line.Outcome + line.Target, StringComparison.Ordinal);
        Assert.Equal("Arrived", result.Import.Name);

        await using var plain = await Package();
        plain.TargetEngine.Audit = new Yawble.Core.Provenance.AuditLog(plain.TargetDb.ConnectionString);
        var file = Path.Combine(plain.Dir, "plain.yawble-team");
        await plain.SourceEngine.ExportTeamAsync(plain.SourceTeam, file, Ct, ExportOptions.Essentials, null);
        await plain.TargetEngine.ImportCreatingAsync(file, "Arrived", MoveRig.MoveId, null, null, Ct);
        Assert.Empty(AuditRows(plain, "teams.moveCreated"));
    }

    private static List<(string Outcome, string Target)> AuditRows(MoveRig r, string method)
    {
        using var c = new Microsoft.Data.Sqlite.SqliteConnection(r.TargetDb.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT outcome, coalesce(target, '') FROM audit_log WHERE method = $m;";
        cmd.Parameters.AddWithValue("$m", method);
        using var rd = cmd.ExecuteReader();
        var rows = new List<(string, string)>();
        while (rd.Read()) rows.Add((rd.GetString(0), rd.GetString(1)));
        return rows;
    }

    [Fact]
    public async Task APackageWithoutASetupJson_GivesNoMoveItemsAndNoMoveLines()
    {
        await using var r = await Package();
        var file = Path.Combine(r.Dir, "plain.yawble-team");
        await r.SourceEngine.ExportTeamAsync(r.SourceTeam, file, Ct, ExportOptions.Essentials, null);
        var result = await r.TargetEngine.ImportCreatingAsync(file, "Arrived", MoveRig.MoveId, null, null, Ct);
        Assert.Null(result.Links);
        Assert.DoesNotContain(await r.TargetEngine.ReadyChecklistAsync(result.Import.TeamId, Ct), i => i.Subject is TeamReadyChecklist.MadeConnection or TeamReadyChecklist.AsksEachRun);
        Assert.DoesNotContain(result.Import.Needs, l => l.Contains("not linked to this team", StringComparison.Ordinal));
    }

    // ---- the lines and the audit line, as pure text

    private static LinkCreateResult Made(IReadOnlyList<LinkRules>? rules = null, IReadOnlyList<LinkNotCreated>? notCreated = null) =>
        new([new LinkMade("api:1", "api", "Twilio", 1)], [new LinkMade("cli:1", "cli", "gh", 2)], [new LinkRenamed("api:1", "api", "Pets", "Pets 2")],
            notCreated ?? [new LinkNotCreated("api:2", "api", "Bad", "its address is not a web address")], [], [new LinkUnbound("api:1", "api", "Twilio", "connection:1")], [], [],
            new Dictionary<string, long>(), rules ?? []);

    [Fact]
    public void TheLines_PutWhatLoosensOrStopsFirst_AndTheCountsLast_InTheWordsOfTheDesign()
    {
        var rules = new LinkRules("api:1", "api", "Twilio",
            [new LinkRuleNote("GET /x", "allow", "it overlaps GET /y")], [new RuleStricter("GET /z", "ask", "deny", "GET /w")], 3, 4, true, 2, "the send policy cannot be written here");
        var lines = TeamMoveNotes.Lines(new SetupData([new SetupEntry("connection:1", "connection", "Twilio account", null)], []), Made([rules]), null);

        Assert.StartsWith("Some rules of Twilio could not be carried: every action asks until you check them", lines.First[0]);
        Assert.Contains(lines.First, l => l.StartsWith("The API Bad was not created: its address is not a web address", StringComparison.Ordinal));
        Assert.Contains(lines.First, l => l.Contains("The API Twilio was made without its Connection Twilio account", StringComparison.Ordinal));
        Assert.Contains(lines.First, l => l.Contains("Pets", StringComparison.Ordinal) && l.Contains("Pets 2", StringComparison.Ordinal));
        Assert.Contains(lines.First, l => l == "Not carried: GET /x (allow) of Twilio; it overlaps GET /y");
        Assert.Contains(lines.First, l => l.StartsWith("Refused for now: GET /z of Twilio; it overlaps GET /w. Change it on the Integrations page.", StringComparison.Ordinal));
        Assert.Contains(lines.First, l => l.StartsWith("The send policy of Twilio was not written", StringComparison.Ordinal));
        Assert.Equal(["3 rules for all teams on this computer were copied for this team (Twilio)", "The package left out 2 rules of Twilio"], lines.Last);
        // the stop-or-loosen lines come before the rule notes
        Assert.True(lines.First.ToList().FindIndex(l => l.StartsWith("The send policy", StringComparison.Ordinal)) < lines.First.ToList().FindIndex(l => l.StartsWith("Not carried", StringComparison.Ordinal)));
    }

    [Fact]
    public void TheAuditLine_NamesWhatWasCreatedReusedAndNotCreated_AndIsCutShort()
    {
        Assert.Equal("created: Twilio; reused: gh; not created: Bad", TeamMoveNotes.AuditText(Made()));
        var many = Made(notCreated: [.. Enumerable.Range(0, 100).Select(i => new LinkNotCreated("k" + i, "api", "Entry-number-" + i, "why"))]);
        var cut = TeamMoveNotes.AuditText(many);
        Assert.True(cut.Length <= 280);
        Assert.EndsWith("\u2026", cut);
        Assert.Equal("nothing was created or reused", TeamMoveNotes.AuditText(new LinkCreateResult([], [], [], [], [], [], [], [], new Dictionary<string, long>(), [])));
    }
}
