using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Bus;
using Yawble.Core.Gateway;
using Yawble.Core.Ipc;
using Yawble.Core.Launch;
using Yawble.Core.Link;
using Yawble.Core.Policy;
using Yawble.Core.Provenance;
using Yawble.Core.Sandboxing;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Launch;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// Team settings > Network > Read the web (teams.read_web, read_web_passthrough and gateway_events.bytes, 0081),
/// through the real RpcDispatcher and UiRpc: teams.readWeb reads or sets it (an on for a team whose runs hold a
/// repository, a variable or a Connection needs confirm: true), teams.add/removeReadWebPassthrough change the passthrough
/// hosts (read as the network asks read a host), teams.readWebSites lists the sites a team read, monitor.readWeb groups a
/// run's requests per host. Sets are audited with who and from where, and a Visitor may only read. Fakes only.
/// </summary>
public class TeamReadWebSettingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Rig : IAsyncDisposable
    {
        public TempDb Db { get; } = new();
        public BusEngine Engine { get; private set; } = null!;
        public RpcDispatcher Rpc { get; private set; } = null!;
        public AuditLog Audit { get; private set; } = null!;
        public long Alpha { get; private set; }
        public long Beta { get; private set; }

        public static async Task<Rig> StartAsync()
        {
            var rig = new Rig();
            rig.Engine = new BusEngine(new BusStore(rig.Db.ConnectionString), new ScriptedRunner(),
                new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false });
            await rig.Engine.CreateTeamAsync("Alpha", ct: Ct);
            await rig.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
            await rig.Engine.CreateTeamAsync("Beta", ct: Ct);
            await rig.Engine.AddMemberAsync("Beta", "Bo", ct: Ct);
            await rig.Engine.StartAsync(Ct);
            var terminals = new TerminalHub(new AppEvents());
            var policies = new PolicyStore(rig.Db.ConnectionString);
            var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
            var dataDir = OperatingSystem.IsWindows() ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data";
            var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
            var ui = new UiRpc(rig.Engine, policies, new MemberLayouts(dataDir, install, home), new FakeModelCredentials(),
                new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, rig.Engine), terminals, 16_384);
            rig.Audit = new AuditLog(rig.Db.ConnectionString);
            rig.Rpc = new RpcDispatcher(new SandboxPlatformInfo(), () => [], ui: ui, audit: rig.Audit);
            var teams = await rig.Engine.TeamsAsync(Ct);
            rig.Alpha = teams.Single(t => t.Name == "Alpha").Id;
            rig.Beta = teams.Single(t => t.Name == "Beta").Id;
            return rig;
        }

        public async Task<JsonNode?> Call(string method, object? args = null, Actor? actor = null) =>
            await Rpc.DispatchAsAsync(actor ?? Actor.Window, method, args is null ? null : System.Text.Json.JsonSerializer.SerializeToNode(args)!.AsObject(), Ct);

        public async Task<RpcException> Refused(string method, object? args = null) =>
            await Assert.ThrowsAsync<RpcException>(() => Call(method, args));

        public async Task<JsonObject> State(long teamId) => (await Call("teams.readWeb", new { teamId }))!.AsObject();

        public async Task<bool> On(long teamId) => (await State(teamId))["on"]!.GetValue<bool>();

        public async Task<List<string>> Passthrough(long teamId) =>
            (await State(teamId))["passthrough"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();

        public void Sql(string sql, params (string, object)[] args)
        {
            using var c = new SqliteConnection(Db.ConnectionString);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v);
            cmd.ExecuteNonQuery();
        }

        public long Connection(string name)
        {
            Sql("INSERT INTO connections (name, store_key, kind, fields, created_at, updated_at) VALUES ($n, $k, 'secret', '[]', '2026-01-01', '2026-01-01');",
                ("$n", name), ("$k", Guid.NewGuid().ToString()));
            using var c = new SqliteConnection(Db.ConnectionString);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT id FROM connections WHERE name = $n;";
            cmd.Parameters.AddWithValue("$n", name);
            return (long)cmd.ExecuteScalar()!;
        }

        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync();
            Db.Dispose();
        }
    }

    private static JsonObject Risks(JsonObject state) => state["risks"]!.AsObject();

    private static List<string> Names(JsonNode? list) => list!.AsArray().Select(n => n!.GetValue<string>()).ToList();

    [Fact]
    public async Task OffByDefault_SetAndReadBack_PerTeam_AndTheGatewaysSettingReadsIt()
    {
        await using var rig = await Rig.StartAsync();
        var gateway = new ReadWebSetting(rig.Db.ConnectionString);
        var state = await rig.State(rig.Alpha);
        Assert.False(state["on"]!.GetValue<bool>());
        Assert.Empty(state["passthrough"]!.AsArray());
        Assert.False(Risks(state)["any"]!.GetValue<bool>()); // a team with no repository, variable or Connection
        Assert.Equal(["GET", "HEAD"], Names(state["limits"]!["methods"]));
        Assert.Equal(RunGateway.MaxUrlBytes, state["limits"]!["maxUrlBytes"]!.GetValue<int>());
        Assert.Equal(20L * 1024 * 1024, state["limits"]!["maxResponseBytes"]!.GetValue<long>());
        Assert.Equal(200L * 1024 * 1024, state["limits"]!["maxRunBytes"]!.GetValue<long>());
        Assert.False(gateway.For("Alpha").On);

        // A team with nothing to carry out turns on without a confirmation.
        Assert.True((await rig.Call("teams.readWeb", new { teamId = rig.Alpha, on = true }))!["on"]!.GetValue<bool>());
        Assert.True(await rig.On(rig.Alpha));
        Assert.False(await rig.On(rig.Beta)); // per team
        Assert.True(gateway.For("Alpha").On);
        Assert.False(gateway.For("Beta").On);

        Assert.False((await rig.Call("teams.readWeb", new { teamId = rig.Alpha, on = false }))!["on"]!.GetValue<bool>());
        Assert.False(gateway.For("Alpha").On);
    }

    [Fact]
    public async Task AnOnOrConfirmThatIsNotTrueOrFalse_IsRefused_AndChangesNothing()
    {
        await using var rig = await Rig.StartAsync();
        foreach (var bad in new object[] { "true", "false", 0, 1, new[] { true }, new { on = true }, 1.5 })
        {
            Assert.Equal("bad_request", (await rig.Refused("teams.readWeb", new { teamId = rig.Alpha, on = bad })).Code);
            Assert.Equal("bad_request", (await rig.Refused("teams.readWeb", new { teamId = rig.Alpha, on = true, confirm = bad })).Code);
        }
        Assert.False(await rig.On(rig.Alpha));
        Assert.DoesNotContain(rig.Audit.Recent(), r => r.Method == "teams.readWeb" && r.Outcome == "done");
    }

    [Fact]
    public async Task AMissingOrUnknownTeam_IsRefused_AndNoTeamChanges()
    {
        await using var rig = await Rig.StartAsync();
        Assert.Equal("bad_params", (await rig.Refused("teams.readWeb", new { on = true })).Code);
        // A number written as text is read as the number: an unknown one names no team, and neither does an unknown uid string.
        Assert.Equal("no_such_team", (await rig.Refused("teams.readWeb", new { teamId = "999999", on = true })).Code);
        Assert.Equal("no_such_team", (await rig.Refused("teams.readWeb", new { teamId = "0194c1a0-0000-7000-8000-00000000dead", on = true })).Code);
        Assert.Equal("bad_params", (await rig.Refused("teams.readWeb", new { teamId = 1.5, on = true })).Code);
        Assert.Equal("no_such_team", (await rig.Refused("teams.readWeb", new { teamId = 999_999, on = true })).Code);
        Assert.Equal("no_such_team", (await rig.Refused("teams.addReadWebPassthrough", new { teamId = 999_999, host = "pinned.example.com" })).Code);
        Assert.Equal("no_such_team", (await rig.Refused("teams.readWebSites", new { teamId = 999_999 })).Code);
        Assert.Equal("bad_params", (await rig.Refused("teams.addReadWebPassthrough", new { host = "pinned.example.com" })).Code);
        Assert.Equal("bad_params", (await rig.Refused("teams.addReadWebPassthrough", new { teamId = rig.Alpha, host = 5 })).Code);
        Assert.False(await rig.On(rig.Alpha));
        Assert.False(await rig.On(rig.Beta));
        Assert.Empty(await rig.Passthrough(rig.Alpha));
    }

    [Fact]
    public async Task ATeamWithAnOwnRepository_NeedsTheConfirmation_AnAppMadeEmptyOneDoesNot()
    {
        await using var rig = await Rig.StartAsync();
        rig.Sql("INSERT INTO team_repos (team_id, path, managed, base_branch, created_at) VALUES ($t, '/repos/app-made', 1, 'main', '2026-01-01');", ("$t", rig.Beta));
        Assert.False(Risks(await rig.State(rig.Beta))["any"]!.GetValue<bool>());

        rig.Sql("INSERT INTO team_repos (team_id, path, managed, base_branch, created_at) VALUES ($t, '/repos/payments', 0, 'main', '2026-01-01');", ("$t", rig.Alpha));
        var risks = Risks(await rig.State(rig.Alpha));
        Assert.True(risks["repository"]!.GetValue<bool>());
        Assert.Empty(risks["variables"]!.AsArray());
        Assert.Empty(risks["connections"]!.AsArray());
        Assert.True(risks["any"]!.GetValue<bool>());
        await AssertNeedsConfirmAsync(rig, rig.Alpha);
    }

    [Fact]
    public async Task ATeamWithOnlyAnAddedRepository_NeedsTheConfirmation()
    {
        await using var rig = await Rig.StartAsync();
        rig.Sql("INSERT INTO team_extra_repos (team_id, name, path, writable, base_branch, created_at) VALUES ($t, 'lib', '/repos/lib', 0, 'main', '2026-01-01');", ("$t", rig.Alpha));
        Assert.True(Risks(await rig.State(rig.Alpha))["repository"]!.GetValue<bool>());
        await AssertNeedsConfirmAsync(rig, rig.Alpha);
    }

    [Fact]
    public async Task ATeamWithOnlyAVariable_NeedsTheConfirmation_AndTheWarningNamesIt()
    {
        await using var rig = await Rig.StartAsync();
        await rig.Engine.SetTeamEnvAsync("Alpha", [new("API_TOKEN", "s3cret-value")], Ct);
        var state = await rig.State(rig.Alpha);
        Assert.False(Risks(state)["repository"]!.GetValue<bool>());
        Assert.Equal(["API_TOKEN"], Names(Risks(state)["variables"]));
        Assert.DoesNotContain("s3cret-value", state.ToJsonString()); // names only, never a value
        Assert.False(Risks(await rig.State(rig.Beta))["any"]!.GetValue<bool>());
        await AssertNeedsConfirmAsync(rig, rig.Alpha);
    }

    [Fact]
    public async Task ATeamWithOnlyAConnection_NeedsTheConfirmation_ThroughAnApiMcpOrMailbox_OfferedToIt()
    {
        await using var rig = await Rig.StartAsync();
        var gh = rig.Connection("GitHub token");
        var mail = rig.Connection("Mailbox");
        var mcp = rig.Connection("Linear");
        var everyone = rig.Connection("Shared key");
        rig.Sql("INSERT INTO apis (name, base_url, connection_id, enabled_all, created_at, updated_at) VALUES ('gh', 'https://api.github.com', $c, 0, '2026-01-01', '2026-01-01');", ("$c", gh));
        rig.Sql("INSERT INTO api_teams (api_id, team_id) SELECT id, $t FROM apis WHERE name = 'gh';", ("$t", rig.Alpha));
        rig.Sql("INSERT INTO email_integrations (name, connection_id, enabled_all, created_at, updated_at) VALUES ('inbox', $c, 0, '2026-01-01', '2026-01-01');", ("$c", mail));
        rig.Sql("INSERT INTO email_integration_teams (email_id, team_id) SELECT id, $t FROM email_integrations WHERE name = 'inbox';", ("$t", rig.Alpha));
        rig.Sql("INSERT INTO mcp_servers (name, command, created_at, updated_at, connection_id) VALUES ('linear', 'npx', '2026-01-01', '2026-01-01', $c);", ("$c", mcp));
        rig.Sql("INSERT INTO mcp_server_teams (server_id, team_id) SELECT id, $t FROM mcp_servers WHERE name = 'linear';", ("$t", rig.Alpha));

        var alpha = Risks(await rig.State(rig.Alpha));
        Assert.Equal(["GitHub token", "Linear", "Mailbox"], Names(alpha["connections"]));
        Assert.False(alpha["repository"]!.GetValue<bool>());
        Assert.Empty(alpha["variables"]!.AsArray());
        // Offered to Alpha only: Beta has none, until one is offered to every team.
        Assert.False(Risks(await rig.State(rig.Beta))["any"]!.GetValue<bool>());
        rig.Sql("INSERT INTO apis (name, base_url, connection_id, enabled_all, created_at, updated_at) VALUES ('all', 'https://api.example.com', $c, 1, '2026-01-01', '2026-01-01');", ("$c", everyone));
        Assert.Equal(["Shared key"], Names(Risks(await rig.State(rig.Beta))["connections"]));
        await AssertNeedsConfirmAsync(rig, rig.Alpha);
        await AssertNeedsConfirmAsync(rig, rig.Beta);
    }

    /// <summary>An on without confirm (or with confirm false) is refused and changes nothing; confirm true turns it on; off needs none.</summary>
    private static async Task AssertNeedsConfirmAsync(Rig rig, long teamId)
    {
        var refused = await rig.Refused("teams.readWeb", new { teamId, on = true });
        Assert.Equal("confirm_needed", refused.Code);
        Assert.Equal(BusEngine.ReadWebConfirmNeeded, refused.Message);
        Assert.Equal("confirm_needed", (await rig.Refused("teams.readWeb", new { teamId, on = true, confirm = false })).Code);
        Assert.False(await rig.On(teamId));
        Assert.True((await rig.Call("teams.readWeb", new { teamId, on = true, confirm = true }))!["on"]!.GetValue<bool>());
        Assert.False((await rig.Call("teams.readWeb", new { teamId, on = false }))!["on"]!.GetValue<bool>());
    }

    [Fact]
    public async Task APassthroughHost_IsNormalisedAsTheNetworkAsksNormalise_AndTheGatewayReadsIt()
    {
        await using var rig = await Rig.StartAsync();
        foreach (var (given, kept) in new[]
        {
            ("Pinned.Example.com", "pinned.example.com"),
            ("pinned.example.com.", "pinned.example.com"),          // a trailing dot
            ("https://Other.Example.org/v1/x?y=1", "other.example.org"), // a URL is read as its host
            ("  third.example.net  ", "third.example.net"),
        })
        {
            var after = (await rig.Call("teams.addReadWebPassthrough", new { teamId = rig.Alpha, host = given }))!["passthrough"]!.AsArray();
            Assert.Contains(kept, after.Select(n => n!.GetValue<string>()));
        }
        // The same host again is kept once.
        await rig.Call("teams.addReadWebPassthrough", new { teamId = rig.Alpha, host = "PINNED.example.com" });
        Assert.Equal(["pinned.example.com", "other.example.org", "third.example.net"], await rig.Passthrough(rig.Alpha));
        Assert.Equal(["pinned.example.com", "other.example.org", "third.example.net"], new ReadWebSetting(rig.Db.ConnectionString).For("Alpha").Passthrough);
        Assert.Empty(await rig.Passthrough(rig.Beta));

        var removed = await rig.Call("teams.removeReadWebPassthrough", new { teamId = rig.Alpha, host = "Other.Example.org." });
        Assert.Equal(["pinned.example.com", "third.example.net"], Names(removed!["passthrough"]));
        Assert.Equal("not_found", (await rig.Refused("teams.removeReadWebPassthrough", new { teamId = rig.Alpha, host = "never.example.com" })).Code);
        Assert.Equal("not_found", (await rig.Refused("teams.removeReadWebPassthrough", new { teamId = rig.Beta, host = "pinned.example.com" })).Code);
    }

    [Theory]
    [InlineData("pinned.example.com:443")]   // a port
    [InlineData("pinned.example.com/")]      // a trailing slash
    [InlineData("pinned.example.com/path")]  // a path
    [InlineData("user@pinned.example.com")]
    [InlineData("93.184.216.34")]            // an IP literal
    [InlineData("https://93.184.216.34/")]
    [InlineData("[::1]")]
    [InlineData("https://[2606:4700::1111]/")]
    [InlineData("")]                         // empty
    [InlineData("   ")]
    [InlineData("localhost")]
    [InlineData("printer.local")]            // a private-network name
    [InlineData("intranet")]
    [InlineData("api.anthropic.com")]        // a model vendor's API (a floor)
    [InlineData("app.yawble.ai")]            // the app's own
    [InlineData("pinned.example.com other.example.com")] // more than one
    [InlineData("pinned.example.com,other.example.com")]
    [InlineData("xn--pypi-5qa.org")]
    public async Task AHostTheNetworkAsksRefuse_IsRefusedAsAPassthroughHost_AndNothingChanges(string host)
    {
        await using var rig = await Rig.StartAsync();
        await rig.Call("teams.addReadWebPassthrough", new { teamId = rig.Alpha, host = "kept.example.com" });
        Assert.Equal("bad_host", (await rig.Refused("teams.addReadWebPassthrough", new { teamId = rig.Alpha, host })).Code);
        Assert.Equal(["kept.example.com"], await rig.Passthrough(rig.Alpha));
    }

    [Fact]
    public async Task ASetAndAPassthroughChange_AreAuditedWithWhoAndFromWhere_AReadIsNot()
    {
        await using var rig = await Rig.StartAsync();
        await rig.State(rig.Alpha);
        await rig.Call("teams.readWebSites", new { teamId = rig.Alpha });
        await rig.Call("monitor.readWeb", new { sinceMinutes = 30 });
        Assert.DoesNotContain(rig.Audit.Recent(), r => r.Method is "teams.readWeb" or "teams.readWebSites" or "monitor.readWeb");

        await rig.Call("teams.readWeb", new { teamId = rig.Alpha, on = true });
        await rig.Call("teams.readWeb", new { teamId = rig.Alpha, on = false }, Actor.CloudViewer("pat@example.com"));
        await rig.Call("teams.addReadWebPassthrough", new { teamId = rig.Alpha, host = "pinned.example.com" }, Actor.CloudViewer("sam@example.com"));
        await rig.Call("teams.removeReadWebPassthrough", new { teamId = rig.Alpha, host = "pinned.example.com" });
        var rows = rig.Audit.Recent().Where(r => r.Method.Contains("ReadWeb", StringComparison.Ordinal) || r.Method == "teams.readWeb").Reverse().ToList();
        Assert.Equal(["teams.readWeb", "teams.readWeb", "teams.addReadWebPassthrough", "teams.removeReadWebPassthrough"], rows.Select(r => r.Method));
        Assert.Equal((Actor.App, "done"), (rows[0].Via, rows[0].Outcome));
        Assert.Equal((Actor.Cloud, "pat@example.com"), (rows[1].Via, rows[1].User));
        Assert.Equal((Actor.Cloud, "sam@example.com"), (rows[2].Via, rows[2].User));
        Assert.All(rows, r => Assert.Contains("team=Alpha", r.Target));

        Assert.True(AuditLog.IsReadOnly("teams.readWeb", new JsonObject { ["teamId"] = 1 }));
        Assert.True(AuditLog.IsReadOnly("teams.readWeb", new JsonObject { ["teamId"] = 1, ["confirm"] = true }));
        Assert.False(AuditLog.IsReadOnly("teams.readWeb", new JsonObject { ["teamId"] = 1, ["on"] = true }));
        Assert.False(AuditLog.IsReadOnly("teams.readWeb", new JsonObject { ["teamId"] = 1, ["on"] = false }));
        Assert.False(AuditLog.IsReadOnly("teams.addReadWebPassthrough", new JsonObject { ["teamId"] = 1, ["host"] = "a.example.com" }));
        Assert.False(AuditLog.IsReadOnly("teams.removeReadWebPassthrough", new JsonObject { ["teamId"] = 1, ["host"] = "a.example.com" }));
    }

    [Fact]
    public void AVisitorMayReadIt_ButNeitherSetItNorChangeAPassthroughHost_AFullViewerMay()
    {
        foreach (var m in new[] { "teams.readWeb", "teams.readWebSites", "teams.addReadWebPassthrough", "teams.removeReadWebPassthrough", "monitor.readWeb" })
            Assert.True(RemoteAccess.OnAllowList(m), m);
        Assert.Null(RemoteAccess.Refusal("teams.readWeb", new JsonObject { ["teamId"] = 1 }, RemoteAccess.Read));
        Assert.Null(RemoteAccess.Refusal("teams.readWeb", new JsonObject { ["teamId"] = 1, ["confirm"] = true }, RemoteAccess.Read));
        Assert.Null(RemoteAccess.Refusal("teams.readWebSites", new JsonObject { ["teamId"] = 1 }, RemoteAccess.Read));
        Assert.Null(RemoteAccess.Refusal("monitor.readWeb", new JsonObject(), RemoteAccess.Read));
        foreach (var on in new[] { true, false })
        {
            var set = new JsonObject { ["teamId"] = 1, ["on"] = on, ["confirm"] = true };
            Assert.Equal(RemoteAccess.ReadOnlyRefusal, RemoteAccess.Refusal("teams.readWeb", set, RemoteAccess.Read));
            Assert.Null(RemoteAccess.Refusal("teams.readWeb", set, RemoteAccess.Full));
        }
        foreach (var m in new[] { "teams.addReadWebPassthrough", "teams.removeReadWebPassthrough" })
        {
            var p = new JsonObject { ["teamId"] = 1, ["host"] = "pinned.example.com" };
            Assert.Equal(RemoteAccess.ReadOnlyRefusal, RemoteAccess.Refusal(m, p, RemoteAccess.Read));
            Assert.Null(RemoteAccess.Refusal(m, p, RemoteAccess.Full));
        }
    }

    [Fact]
    public async Task TheSitesATeamRead_AreCountedPerHost_ForThatTeamOnly()
    {
        await using var rig = await Rig.StartAsync();
        var log = new GatewayLog(rig.Db.ConnectionString);
        var now = DateTimeOffset.UtcNow;
        void Read(long run, string member, string host, long bytes, string kind = GatewayEventKinds.ReadWeb) =>
            log.Write(new GatewayEvent(run, member, now, kind, false, host, "GET", $"https://{host}/x", 200) { Bytes = bytes });
        Read(1, "Alpha/Ada", "docs.example.com", 1000);
        Read(1, "Alpha/Ada", "Docs.Example.com", 500);
        Read(2, "Alpha/Ada", "docs.example.com", 250);
        Read(2, "Alpha/Ada", "news.example.org", 10_000);
        Read(2, "Alpha/Ada", "news.example.org", 0, GatewayEventKinds.ReadWebDenied);
        Read(3, "Beta/Bo", "docs.example.com", 7);
        Read(4, "Alphabet/Al", "docs.example.com", 7); // another team whose name starts the same

        var sites = (await rig.Call("teams.readWebSites", new { teamId = rig.Alpha }))!["sites"]!.AsArray();
        Assert.Equal(2, sites.Count);
        Assert.Equal("news.example.org", sites[0]!["host"]!.GetValue<string>());
        Assert.Equal((1L, 10_000L), (sites[0]!["requests"]!.GetValue<long>(), sites[0]!["bytes"]!.GetValue<long>()));
        Assert.Equal("docs.example.com", sites[1]!["host"]!.GetValue<string>().ToLowerInvariant());
        Assert.Equal((3L, 1750L), (sites[1]!["requests"]!.GetValue<long>(), sites[1]!["bytes"]!.GetValue<long>()));

        var beta = (await rig.Call("teams.readWebSites", new { teamId = rig.Beta }))!["sites"]!.AsArray();
        Assert.Equal(7L, Assert.Single(beta)!["bytes"]!.GetValue<long>());
    }

    [Fact]
    public async Task TheMonitorsReadWebLines_AreOnePerRunAndHost_NeverOnePerRequest()
    {
        await using var rig = await Rig.StartAsync();
        var log = new GatewayLog(rig.Db.ConnectionString);
        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < 40; i++)
            log.Write(new GatewayEvent(11, "Alpha/Ada", now.AddSeconds(i - 60), GatewayEventKinds.ReadWeb, false, i % 2 == 0 ? "docs.example.com" : "DOCS.example.com", "GET", $"https://docs.example.com/p{i}", 200) { Bytes = 100 });
        log.Write(new GatewayEvent(11, "Alpha/Ada", now, GatewayEventKinds.ReadWebDenied, true, "docs.example.com", "POST", "https://docs.example.com/form", 403));
        log.Write(new GatewayEvent(11, "Alpha/Ada", now, GatewayEventKinds.ReadWeb, false, "cdn.example.net", "HEAD", "https://cdn.example.net/a", 200) { Bytes = 0 });
        log.Write(new GatewayEvent(12, "Alpha/Ada", now, GatewayEventKinds.ReadWeb, false, "docs.example.com", "GET", "https://docs.example.com/", 200) { Bytes = 5 });
        log.Write(new GatewayEvent(13, "Beta/Bo", now, GatewayEventKinds.ReadWeb, false, "docs.example.com", "GET", "https://docs.example.com/", 200) { Bytes = 9 });
        log.Write(new GatewayEvent(11, "Alpha/Ada", now, GatewayEventKinds.ConnectAllowed, false, "docs.example.com", "CONNECT", "docs.example.com:443", 200));
        log.Write(new GatewayEvent(14, "Alpha/Ada", now.AddHours(-6), GatewayEventKinds.ReadWeb, false, "old.example.com", "GET", "https://old.example.com/", 200) { Bytes = 1 });

        var groups = (await rig.Call("monitor.readWeb", new { sinceMinutes = 60 }))!["groups"]!.AsArray().Select(g => g!.AsObject()).ToList();
        Assert.Equal(4, groups.Count);
        var docs = groups.Single(g => g["key"]!.GetValue<string>() == "11|docs.example.com");
        Assert.Equal(("Alpha", "Ada", "docs.example.com"), (docs["team"]!.GetValue<string>(), docs["member"]!.GetValue<string>(), docs["host"]!.GetValue<string>()));
        Assert.Equal((40L, 1L, 4000L), (docs["requests"]!.GetValue<long>(), docs["refused"]!.GetValue<long>(), docs["bytes"]!.GetValue<long>()));
        Assert.Equal(11L, docs["run"]!.GetValue<long>());
        Assert.True(string.CompareOrdinal(docs["firstAt"]!.GetValue<string>(), docs["lastAt"]!.GetValue<string>()) < 0);
        Assert.Contains(groups, g => g["key"]!.GetValue<string>() == "11|cdn.example.net");
        Assert.Contains(groups, g => g["key"]!.GetValue<string>() == "12|docs.example.com");
        Assert.Contains(groups, g => g["key"]!.GetValue<string>() == "13|docs.example.com" && g["team"]!.GetValue<string>() == "Beta");
        Assert.DoesNotContain(groups, g => g["host"]!.GetValue<string>() == "old.example.com"); // outside the window

        // A limit keeps the newest groups; a window past four hours is held to four hours.
        Assert.Single((await rig.Call("monitor.readWeb", new { sinceMinutes = 60, limit = 1 }))!["groups"]!.AsArray());
        Assert.DoesNotContain((await rig.Call("monitor.readWeb", new { sinceMinutes = 100_000 }))!["groups"]!.AsArray(), g => g!["host"]!.GetValue<string>() == "old.example.com");
    }

    [Fact]
    public void TheDocs_SayWhatReadTheWebAllowsLogsAndWhichProgramsAreNotGivenTheCa()
    {
        var root = AppContext.BaseDirectory;
        for (var dir = new DirectoryInfo(root); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "docs", "features.md"))) { root = dir.FullName; break; }
        var features = File.ReadAllText(Path.Combine(root, "docs", "features.md"));
        var text = string.Join(' ', features.Split((char[])['\r', '\n', ' '], StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("### Read the web", features);
        Assert.Contains("A GET can carry data out in its address", text);
        Assert.Contains("only `GET` and `HEAD` pass", text);
        Assert.Contains(".NET and PowerShell on Windows, and .NET on macOS, are not given the CA", text);
        Assert.Contains("Passthrough hosts", text);
    }
}
