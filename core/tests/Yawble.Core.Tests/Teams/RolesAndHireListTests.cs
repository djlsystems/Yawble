using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Agents.Profiles;
using Yawble.Core.Bus;
using Yawble.Core.Gateway;
using Yawble.Core.Ipc;
using Yawble.Core.Launch;
using Yawble.Core.Link;
using Yawble.Core.Policy;
using Yawble.Core.Provenance;
using Yawble.Core.Sandboxing;
using Yawble.Core.Skills;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Launch;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The role catalog (roles.*), a team's hire list (teams.hireList / teams.setHireList, the defaults and New team) and
/// hiring that follows it (the Manager's hire and hiring tools). Fake runners only: no agent CLI runs.
/// </summary>
public class RolesAndHireListTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Rig : IAsyncDisposable
    {
        public TempDb Db { get; } = new();
        public BusEngine Bus { get; private set; } = null!;
        public RpcDispatcher Rpc { get; private set; } = null!;
        public AgentChangeLog Log { get; private set; } = null!;

        public static async Task<Rig> StartAsync(IAgentRunner? runner = null)
        {
            var rig = new Rig();
            rig.Log = new AgentChangeLog(rig.Db.ConnectionString, null, (_, m) => m);
            rig.Bus = new BusEngine(rig.Db.OpenStore(), runner ?? new UnavailableRunner(), new BusOptions
            {
                SafetyPoll = TimeSpan.FromMilliseconds(100),
                IdleOffer = false,
                Skills = new SkillCatalog(rig.Db.ConnectionString),
                AvailableAgents = _ => Task.FromResult<IReadOnlyList<AgentChoice>>(
                    [new AgentChoice("claude", true, "installed and signed in"), new AgentChoice("codex", true, "installed and signed in"),
                     new AgentChoice("grok", false, "not installed on this computer")]),
            })
            {
                NameRandom = new Random(7),
                AgentChanges = rig.Log,
            };
            await rig.Bus.StartAsync(Ct);
            var terminals = new TerminalHub(new AppEvents());
            var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
            var dataDir = OperatingSystem.IsWindows() ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data";
            var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
            var ui = new UiRpc(rig.Bus, new PolicyStore(rig.Db.ConnectionString), new MemberLayouts(dataDir, install, home), new FakeModelCredentials(),
                new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, rig.Bus), terminals, 16_384);
            rig.Rpc = new RpcDispatcher(new SandboxPlatformInfo(), () => [], ui: ui);
            await rig.Call("teams.setDefaults", new { memberNamesText = "Priya\nTomas\nWren\nAmara\nZed" });
            return rig;
        }

        public async Task<JsonNode?> Call(string method, object? args = null) =>
            await WireId.WithTeamNumberAsync(Bus, method, Rpc.DispatchAsync(method, args is null ? null : JsonSerializer.SerializeToNode(args)!.AsObject(), Ct));

        public async Task<RpcException> Refused(string method, object? args = null) =>
            await Assert.ThrowsAsync<RpcException>(() => Call(method, args));

        public async Task<IReadOnlyList<MemberRow>> Members(string team) =>
            (await Bus.AllMemberRowsAsync(Ct)).Where(m => m.Team == team).ToList();

        public async ValueTask DisposeAsync()
        {
            await Bus.DisposeAsync();
            Db.Dispose();
        }
    }

    private static async Task<(string Text, bool Error)> Tool(RunContext run, string tool, object args)
    {
        var body = new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = JsonSerializer.SerializeToNode(args) },
        };
        var reply = await new McpBusServer(run).HandleAsync(Encoding.UTF8.GetBytes(body.ToJsonString()), Ct);
        var result = JsonNode.Parse(reply.Json!)!["result"]!;
        return (result["content"]![0]!["text"]!.GetValue<string>(), result["isError"]!.GetValue<bool>());
    }

    /// <summary>A rig whose team "Alpha" Manager runs <paramref name="script"/> once (after <paramref name="setUp"/>), waited for.</summary>
    private static async Task<Rig> ManagerRunAsync(Func<Rig, long, Task> setUp, Func<RunContext, Task> script)
    {
        var done = new TaskCompletionSource();
        var runner = new ScriptedRunner();
        runner.On("Alpha/Manager", async (run, _) =>
        {
            try { await script(run); done.TrySetResult(); }
            catch (Exception e) { done.TrySetException(e); }
            return RunResult.Ok;
        });
        var rig = await Rig.StartAsync(runner);
        var teamId = (await rig.Call("teams.create", new { noRepo = true, name = "Alpha", managerCli = "claude", members = Array.Empty<object>(), hireList = Array.Empty<object>() }))!["teamId"]!.GetValue<long>();
        await setUp(rig, teamId);
        await rig.Bus.PersonTellAsync("Alpha", "Manager", "build it", ct: Ct);
        await done.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        return rig;
    }

    // ---------------------------------------------------------------- the catalog

    [Fact]
    public async Task TheSixStartingRolesAreSeeded_AndTheCatalogRoundTrips()
    {
        await using var rig = await Rig.StartAsync();
        var roles = (await rig.Call("roles.list"))!.AsArray();
        Assert.Equal(["Developer", "Tester", "Reviewer", "Researcher", "Architect", "Writer"], roles.Select(r => r!["name"]!.GetValue<string>()));
        Assert.Equal("Writes the code and its unit tests on its own branch.", roles[0]!["job"]!.GetValue<string>());
        Assert.Contains("reports exactly what passed and failed", roles[1]!["job"]!.GetValue<string>());
        Assert.Contains("does not rewrite", roles[2]!["job"]!.GetValue<string>());
        Assert.All(roles, r => Assert.Equal("claude", r!["agent"]!.GetValue<string>()));
        Assert.All(roles, r => Assert.Null(r!["model"]));

        await rig.Call("roles.save", new { name = "Designer", job = "Draws the screens.", agent = "codex", model = "gpt-5" });
        await rig.Call("roles.save", new { name = "Writer", job = "Writes the docs.", agent = "codex", model = (string?)null, originalName = "Writer" });
        roles = (await rig.Call("roles.list"))!.AsArray();
        var designer = roles.Single(r => r!["name"]!.GetValue<string>() == "Designer")!;
        Assert.Equal(("Draws the screens.", "codex", "gpt-5"), (designer["job"]!.GetValue<string>(), designer["agent"]!.GetValue<string>(), designer["model"]!.GetValue<string>()));
        Assert.Equal("Writes the docs.", roles.Single(r => r!["name"]!.GetValue<string>() == "Writer")!["job"]!.GetValue<string>());

        Assert.Equal("bad_name", (await rig.Refused("roles.save", new { name = "Code Reviewer", job = "x", agent = "claude" })).Code);
        Assert.Equal("bad_role", (await rig.Refused("roles.save", new { name = "Lead", job = " ", agent = "claude" })).Code);
        Assert.Equal("bad_cli", (await rig.Refused("roles.save", new { name = "Lead", job = "Leads.", agent = "nonesuch" })).Code);
        Assert.Equal("exists", (await rig.Refused("roles.save", new { name = "tester", job = "Tests.", agent = "claude" })).Code);

        await rig.Call("roles.remove", new { name = "Designer" });
        Assert.DoesNotContain((await rig.Call("roles.list"))!.AsArray(), r => r!["name"]!.GetValue<string>() == "Designer");
    }

    [Fact]
    public async Task RemovingARoleAHireListUses_IsRefusedNamingTheTeams_AndARenameFollowsIntoTheList()
    {
        await using var rig = await Rig.StartAsync();
        foreach (var team in new[] { "Team B", "Team A" })
        {
            var id = (await rig.Call("teams.create", new { noRepo = true, name = team, managerCli = "claude", members = Array.Empty<object>() }))!["teamId"]!.GetValue<long>();
            await rig.Call("teams.setHireList", new { team = id, rows = new object[] { new { role = "Tester", agent = "claude", model = (string?)null } } });
        }
        var refused = await rig.Refused("roles.remove", new { name = "Tester" });
        Assert.Equal("in_use", refused.Code);
        Assert.Equal("Role Tester is used by the hire list of: Team A, Team B", refused.Message);

        await rig.Call("roles.save", new { name = "Checker", job = "Checks it.", agent = "claude", originalName = "Tester" });
        var list = (await rig.Call("teams.hireList", new { team = "Team A" }))!.AsArray();
        Assert.Equal("Checker", Assert.Single(list)!["role"]!.GetValue<string>());
        Assert.Equal("Checks it.", list[0]!["job"]!.GetValue<string>());
    }

    // ---------------------------------------------------------------- the hire list: Team settings, defaults, New team

    [Fact]
    public async Task TheHireList_IsSetInTeamSettings_StartsFromTheDefaults_AndIsSetOnNewTeam()
    {
        await using var rig = await Rig.StartAsync();
        Assert.Empty((await rig.Call("teams.defaults"))!["hireList"]!.AsArray());
        await rig.Call("teams.setDefaults", new { hireList = new object[] { new { role = "developer", agent = "codex", model = "gpt-5" }, new { role = "Tester", agent = "claude", model = "" } } });
        var defaults = (await rig.Call("teams.defaults"))!["hireList"]!.AsArray();
        Assert.Equal(["Developer", "Tester"], defaults.Select(r => r!["role"]!.GetValue<string>()));
        Assert.Null(defaults[1]!["model"]); // blank: the agent's default
        Assert.Equal("no_such_role", (await rig.Refused("teams.setDefaults", new { hireList = new object[] { new { role = "Juggler", agent = "claude" } } })).Code);

        // A new team without a hireList starts from the defaults.
        var fromDefaults = (await rig.Call("teams.create", new { noRepo = true, name = "alpha", managerCli = "claude", members = Array.Empty<object>() }))!["teamId"]!.GetValue<long>();
        var list = (await rig.Call("teams.hireList", new { teamId = fromDefaults }))!.AsArray();
        Assert.Equal(("Developer", "codex", "gpt-5"), (list[0]!["role"]!.GetValue<string>(), list[0]!["agent"]!.GetValue<string>(), list[0]!["model"]!.GetValue<string>()));
        Assert.Equal("Writes the code and its unit tests on its own branch.", list[0]!["job"]!.GetValue<string>());

        // New team with its own list and a member row with a role (no name: named for the role; its agent and model as given).
        var beta = (await rig.Call("teams.create", new
        {
            noRepo = true, name = "beta", managerCli = "claude",
            members = new object[] { new { name = "", cli = "codex", model = "gpt-5-mini", role = "Reviewer" }, new { name = "Developer Zed", cli = "claude" } },
            hireList = new object[] { new { role = "Reviewer", agent = "codex", model = (string?)null } },
        }))!["teamId"]!.GetValue<long>();
        var betaList = (await rig.Call("teams.hireList", new { team = "beta" }))!.AsArray();
        var reviewerRow = Assert.Single(betaList)!;
        var members = await rig.Members("beta");
        var reviewer = members.Single(m => m.Name.StartsWith("Reviewer", StringComparison.Ordinal));
        Assert.Equal(("Reviewer", "codex", "gpt-5-mini"), (reviewer.HireRole, reviewer.Cli, reviewer.Model));
        Assert.Contains("reports findings, does not rewrite", reviewer.Instructions);
        Assert.Null(members.Single(m => m.Name == "DeveloperZed").HireRole);
        Assert.Equal(("Reviewer", "codex"), (reviewerRow["role"]!.GetValue<string>(), reviewerRow["agent"]!.GetValue<string>()));
        Assert.Null(reviewerRow["model"]);
        Assert.Contains("reports findings, does not rewrite", reviewerRow["job"]!.GetValue<string>());
        Assert.Equal(["agent", "job", "model", "role"], reviewerRow.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal));

        // teams.agents carries the hire role as member.hireRole; member.role stays manager / member.
        var cards = (await rig.Call("teams.agents", new { teamId = beta }))!.AsArray().Select(c => c!["member"]!).ToList();
        var card = cards.Single(c => c["id"]!.GetValue<long>() == reviewer.Id);
        Assert.Equal(("member", "Reviewer"), (card["role"]!.GetValue<string>(), card["hireRole"]!.GetValue<string>()));
        Assert.Null(cards.Single(c => c["role"]!.GetValue<string>() == "manager")["hireRole"]);

        // Team settings > Hiring replaces the list; an empty list empties it; a role twice or no agent is refused.
        await rig.Call("teams.setHireList", new { team = beta, rows = new object[] { new { role = "Tester", agent = "claude" }, new { role = "Developer", agent = "codex", model = "gpt-5" } } });
        Assert.Equal(["Tester", "Developer"], (await rig.Call("teams.hireList", new { team = beta }))!.AsArray().Select(r => r!["role"]!.GetValue<string>()));
        Assert.Equal("exists", (await rig.Refused("teams.setHireList", new { team = beta, rows = new object[] { new { role = "Tester", agent = "claude" }, new { role = "tester", agent = "codex" } } })).Code);
        Assert.Equal("bad_cli", (await rig.Refused("teams.setHireList", new { team = beta, rows = new object[] { new { role = "Tester", agent = "nonesuch" } } })).Code);
        await rig.Call("teams.setHireList", new { team = beta, rows = Array.Empty<object>() });
        Assert.Empty((await rig.Call("teams.hireList", new { team = beta }))!.AsArray());
    }

    [Fact]
    public void TheNewCallsAreClassified_ReadsForEveryViewer_ChangesAudited()
    {
        Assert.True(UiRpc.Handles("roles.list"));
        Assert.True(AuditLog.IsReadOnly("roles.list"));
        Assert.True(AuditLog.IsReadOnly("teams.hireList"));
        Assert.False(AuditLog.IsReadOnly("teams.setHireList"));
        Assert.False(AuditLog.IsReadOnly("roles.save"));
        Assert.False(AuditLog.IsReadOnly("roles.remove"));
        Assert.Equal(RemoteAccess.Kind.Reads, RemoteAccess.Kinds["teams.hireList"]);
        Assert.Equal(RemoteAccess.Kind.Changes, RemoteAccess.Kinds["roles.remove"]);
    }

    // ---------------------------------------------------------------- hiring follows the list

    [Fact]
    public async Task WithAHireList_HireTakesTheRowsAgentModelAndJob_AndRefusesWhatIsNotOnIt()
    {
        var results = new Dictionary<string, (string Text, bool Error)>();
        await using var rig = await ManagerRunAsync(
            async (r, teamId) => await r.Call("teams.setHireList", new
            {
                team = teamId,
                rows = new object[] { new { role = "Developer", agent = "codex", model = "gpt-5" }, new { role = "Tester", agent = "claude", model = (string?)null } },
            }),
            async run =>
            {
                results["hiring"] = await Tool(run, "hiring", new { });
                results["dev"] = await Tool(run, "hire", new { role = "Developer" });
                results["dev2"] = await Tool(run, "hire", new { role = "developer", cli = "codex" }); // the row's own agent: fine
                results["tester"] = await Tool(run, "hire", new { role = "Tester", name = "Tester Wren" });
                results["noRole"] = await Tool(run, "hire", new { name = "Developer" });
                results["offList"] = await Tool(run, "hire", new { role = "Writer" });
                results["cli"] = await Tool(run, "hire", new { role = "Developer", cli = "claude" });
                results["job"] = await Tool(run, "hire", new { role = "Developer", job = "Developer: anything I like" });
                results["name"] = await Tool(run, "hire", new { role = "Tester", name = "Developer" });
            });

        var hiring = results["hiring"].Text;
        Assert.Contains("\"role\":\"Developer\"", hiring);
        Assert.Contains("\"description\":\"Writes the code and its unit tests on its own branch.\"", hiring);
        Assert.Contains("\"agent\":\"codex\",\"model\":\"gpt-5\",\"ready\":true", hiring);
        Assert.DoesNotContain("Writer", hiring);

        Assert.False(results["dev"].Error, results["dev"].Text);
        Assert.Contains("(codex, gpt-5) as Developer", results["dev"].Text);
        Assert.False(results["dev2"].Error, results["dev2"].Text);
        Assert.False(results["tester"].Error, results["tester"].Text);
        Assert.Contains("hired TesterWren (claude) as Tester", results["tester"].Text);

        Assert.True(results["noRole"].Error);
        Assert.Contains("role_required", results["noRole"].Text);
        Assert.Contains("Developer, Tester", results["noRole"].Text);
        Assert.True(results["offList"].Error);
        Assert.Contains("not_on_list", results["offList"].Text);
        Assert.Contains("the roles you may hire: Developer, Tester", results["offList"].Text);
        Assert.True(results["cli"].Error);
        Assert.Contains("bad_cli", results["cli"].Text);
        Assert.Contains("runs on codex", results["cli"].Text);
        Assert.True(results["job"].Error);
        Assert.Contains("bad_job", results["job"].Text);
        Assert.True(results["name"].Error);
        Assert.Contains("bad_name", results["name"].Text);

        var members = (await rig.Members("Alpha")).Where(m => m.Role == "member").ToList();
        Assert.Equal(3, members.Count); // a row without a setting does not limit: two developers
        var devs = members.Where(m => m.HireRole == "Developer").ToList();
        Assert.Equal(2, devs.Count);
        Assert.All(devs, d => Assert.Equal(("codex", "gpt-5", "Writes the code and its unit tests on its own branch."), (d.Cli, d.Model, d.Instructions)));
        var tester = members.Single(m => m.HireRole == "Tester");
        Assert.Equal(("TesterWren", "claude", ""), (tester.Name, tester.Cli, tester.Model));

        // The change log records the role with the hire.
        var row = Assert.Single(rig.Log.HistoryOfMember("Alpha", devs[0].Name));
        Assert.Equal((AgentChangeLog.HowManagerHire, "codex", "gpt-5"), (row.How, row.ToAgent, row.ToModel));
        Assert.StartsWith("role Developer", row.Detail);
    }

    [Fact]
    public async Task AnEmptyHireList_KeepsTodaysHiring()
    {
        var results = new List<(string Text, bool Error)>();
        await using var rig = await ManagerRunAsync((_, _) => Task.CompletedTask, async run =>
        {
            results.Add(await Tool(run, "hiring", new { }));
            results.Add(await Tool(run, "hire", new { name = "Developer Dana", cli = "codex", job = "Developer: writes the console app" }));
            results.Add(await Tool(run, "hire", new { name = "Tester" }));
            results.Add(await Tool(run, "hire", new { }));
        });
        Assert.StartsWith("[", results[0].Text); // every agent
        Assert.Contains("\"cli\":\"grok\",\"ready\":false", results[0].Text);
        Assert.Contains("hired DeveloperDana (codex) into team Alpha", results[1].Text);
        Assert.False(results[2].Error, results[2].Text);
        Assert.True(results[3].Error);
        Assert.Contains("'name' is required", results[3].Text);
        var members = (await rig.Members("Alpha")).Where(m => m.Role == "member").ToList();
        Assert.Equal("Developer: writes the console app", members.Single(m => m.Name == "DeveloperDana").Instructions);
        Assert.All(members, m => Assert.Null(m.HireRole));
        Assert.Null(Assert.Single(rig.Log.HistoryOfMember("Alpha", "DeveloperDana")).Detail);
    }

    [Fact]
    public async Task TheStatusToolEndsWithTheRunSlots()
    {
        string? status = null;
        await using var rig = await ManagerRunAsync((_, _) => Task.CompletedTask, async run => status = (await Tool(run, "status", new { })).Text);
        Assert.Matches(@"Run slots: \d+ in use of \d+ on this computer; \d+ run\(s\) queued for a slot\.$", status);
    }

    [Fact]
    public async Task ANewRole_ThroughTheShellsCalls_IsHiredAndShownOnTheTile_AndARenameFollowsEverywhere()
    {
        (string Text, bool Error) hired = default;
        long teamId = 0;
        await using var rig = await ManagerRunAsync(
            async (r, id) =>
            {
                teamId = id;
                // Settings > Teams > Roles adds a role; Team settings > Hiring puts it on the team's list.
                await r.Call("roles.save", new { name = "Designer", job = "Draws the screens.", agent = "codex", model = "gpt-5" });
                var saved = (await r.Call("teams.setHireList", new { team = id, rows = new object[] { new { role = "designer", agent = "codex", model = "  " } } }))!.AsArray();
                var row = Assert.Single(saved)!.AsObject();
                Assert.Equal(["agent", "job", "model", "role"], row.Select(p => p.Key).Order(StringComparer.Ordinal));
                Assert.Equal(("Designer", "Draws the screens.", "codex"), (row["role"]!.GetValue<string>(), row["job"]!.GetValue<string>(), row["agent"]!.GetValue<string>()));
                Assert.Null(row["model"]); // blank: the agent's default
            },
            async run => hired = await Tool(run, "hire", new { role = "Designer" }));

        Assert.False(hired.Error, hired.Text);
        Assert.Contains("(codex) as Designer", hired.Text);
        var list = (await rig.Call("teams.hireList", new { teamId }))!.AsArray();
        Assert.Equal("Designer", Assert.Single(list)!["role"]!.GetValue<string>());

        static async Task<JsonNode> Tile(Rig rig, long teamId) =>
            (await rig.Call("teams.agents", new { teamId }))!.AsArray().Select(c => c!["member"]!).Single(m => m["role"]!.GetValue<string>() == "member");
        var tile = await Tile(rig, teamId);
        Assert.Equal("Designer", tile["hireRole"]!.GetValue<string>());
        Assert.StartsWith("Designer", tile["name"]!.GetValue<string>());
        var member = (await rig.Members("Alpha")).Single(m => m.Role == "member");
        Assert.Equal(("codex", "", "Draws the screens."), (member.Cli, member.Model, member.Instructions));

        // The default hire list uses it too; a rename follows into the team's list, the default list and the member.
        await rig.Call("teams.setDefaults", new { hireList = new object[] { new { role = "Designer", agent = "claude", model = (string?)null } } });
        await rig.Call("roles.save", new { name = "Painter", job = "Paints the screens.", agent = "codex", originalName = "designer" });
        Assert.Equal("Painter", Assert.Single((await rig.Call("teams.hireList", new { team = "Alpha" }))!.AsArray())!["role"]!.GetValue<string>());
        Assert.Equal("Painter", Assert.Single((await rig.Call("teams.defaults"))!["hireList"]!.AsArray())!["role"]!.GetValue<string>());
        Assert.Equal("Painter", (await Tile(rig, teamId))["hireRole"]!.GetValue<string>());

        // Removing it is refused while the team's list uses it, then while the default list does, then allowed.
        var refused = await rig.Refused("roles.remove", new { name = "Painter" });
        Assert.Equal(("in_use", "Role Painter is used by the hire list of: Alpha"), (refused.Code, refused.Message));
        await rig.Call("teams.setHireList", new { team = teamId, rows = Array.Empty<object>() });
        refused = await rig.Refused("roles.remove", new { name = "Painter" });
        Assert.Equal("in_use", refused.Code);
        Assert.Contains("default hire list", refused.Message);
        await rig.Call("teams.setDefaults", new { hireList = Array.Empty<object>() });
        await rig.Call("roles.remove", new { name = "Painter" });
        Assert.DoesNotContain((await rig.Call("roles.list"))!.AsArray(), r => r!["name"]!.GetValue<string>() == "Painter");
        Assert.Equal("no_such_role", (await rig.Refused("roles.save", new { name = "Sculptor", job = "x", agent = "claude", originalName = "Painter" })).Code);
    }

    // ---------------------------------------------------------------- a count or a ratio per row (0083)

    [Fact]
    public async Task ACountAndARatio_RoundTrip_ARowWithoutKeepsItsShape_AndARenameFollowsTheRatio()
    {
        await using var rig = await Rig.StartAsync();
        var team = (await rig.Call("teams.create", new { noRepo = true, name = "Alpha", managerCli = "claude", members = Array.Empty<object>(), hireList = Array.Empty<object>() }))!["teamId"]!.GetValue<long>();
        var saved = (await rig.Call("teams.setHireList", new
        {
            team,
            rows = new object[]
            {
                new { role = "Developer", agent = "codex", model = (string?)null, count = 2 },
                new { role = "Tester", agent = "claude", model = (string?)null, ratioOf = " developer ", ratioEvery = 3 },
                new { role = "Reviewer", agent = "claude", model = (string?)null, count = (int?)null, ratioOf = (string?)null, ratioEvery = (int?)null },
            },
        }))!.AsArray();
        Assert.Equal(saved.ToJsonString(), (await rig.Call("teams.hireList", new { team }))!.ToJsonString());
        Assert.Equal(2, saved[0]!["count"]!.GetValue<int>());
        Assert.Equal(["agent", "count", "job", "model", "role"], saved[0]!.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.Equal(("Developer", 3), (saved[1]!["ratioOf"]!.GetValue<string>(), saved[1]!["ratioEvery"]!.GetValue<int>())); // the list's spelling
        Assert.Equal(["agent", "job", "model", "ratioEvery", "ratioOf", "role"], saved[1]!.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.Equal(["agent", "job", "model", "role"], saved[2]!.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal)); // unset: as before

        using (var store = rig.Db.OpenStore())
            Assert.Equal([new HireListRow("Developer", "codex", null, 2), new HireListRow("Tester", "claude", null, null, "Developer", 3), new HireListRow("Reviewer", "claude", null)],
                store.HireList(team));

        // A rename of the counted role follows into the ratio, on the team's list and the default list.
        await rig.Call("teams.setDefaults", new { hireList = new object[] { new { role = "Developer", agent = "claude", count = 4 }, new { role = "Tester", agent = "claude", ratioOf = "Developer", ratioEvery = 2 } } });
        await rig.Call("roles.save", new { name = "Coder", job = "Writes the code.", agent = "claude", originalName = "Developer" });
        var list = (await rig.Call("teams.hireList", new { team }))!.AsArray();
        Assert.Equal(("Coder", "Coder"), (list[0]!["role"]!.GetValue<string>(), list[1]!["ratioOf"]!.GetValue<string>()));
        var defaults = (await rig.Call("teams.defaults"))!["hireList"]!.AsArray();
        Assert.Equal(("Coder", 4, "Coder", 2), (defaults[0]!["role"]!.GetValue<string>(), defaults[0]!["count"]!.GetValue<int>(),
            defaults[1]!["ratioOf"]!.GetValue<string>(), defaults[1]!["ratioEvery"]!.GetValue<int>()));

        // A new team from the defaults keeps the settings.
        var beta = (await rig.Call("teams.create", new { noRepo = true, name = "Beta", managerCli = "claude", members = Array.Empty<object>() }))!["teamId"]!.GetValue<long>();
        using (var store = rig.Db.OpenStore())
            Assert.Equal([new HireListRow("Coder", "claude", null, 4), new HireListRow("Tester", "claude", null, null, "Coder", 2)], store.HireList(beta));
    }

    [Theory]
    [InlineData("{\"count\":null}")]
    [InlineData("{\"ratioEvery\":null}")]
    [InlineData("{\"ratioOf\":null}")]
    [InlineData("{\"count\":null,\"ratioOf\":null,\"ratioEvery\":null}")]
    public async Task Card1030_NullsAreUnsetAndInvalidTypesAreRefused(string fields)
    {
        string hiring = "";
        await using var rig = await ManagerRunAsync(async (r, team) =>
        {
            var row = JsonNode.Parse(fields)!.AsObject();
            row["role"] = "Tester";
            row["agent"] = "claude";
            await r.Call("teams.setHireList", new { team, rows = new[] { row } });
            var saved = Assert.Single((await r.Call("teams.hireList", new { team }))!.AsArray())!.AsObject();
            foreach (var key in new[] { "count", "ratioOf", "ratioEvery" }) Assert.False(saved.ContainsKey(key));

            foreach (var field in new[] { "count", "ratioEvery" })
            foreach (var json in new[] { "1.5", "\"2\"", "true", "{}", "[]" })
            {
                var invalid = new JsonObject { ["role"] = "Tester", ["agent"] = "claude", [field] = JsonNode.Parse(json) };
                Assert.Equal("bad_params", (await r.Refused("teams.setHireList", new { team, rows = new[] { invalid } })).Code);
            }
            Assert.Equal("bad_hire_list", (await r.Refused("teams.setHireList", new
            {
                team, rows = new object[] { new { role = "Developer", agent = "claude" }, new { role = "Tester", agent = "claude", ratioOf = "Developer", ratioEvery = (int?)null } },
            })).Code);
        }, async run => hiring = (await Tool(run, "hiring", new { })).Text);
        Assert.False(Assert.Single(JsonNode.Parse(hiring)!["hireList"]!.AsArray())!.AsObject().ContainsKey("setting"));
    }

    [Theory]
    [InlineData("5")]
    [InlineData("true")]
    public async Task Card1030_NonStringRatioRoleIsRefused(string json)
    {
        await using var rig = await Rig.StartAsync();
        var team = (await rig.Call("teams.create", new { noRepo = true, name = "Alpha", managerCli = "claude", members = Array.Empty<object>(), hireList = Array.Empty<object>() }))!["teamId"]!.GetValue<long>();
        await rig.Call("teams.setHireList", new { team, rows = new object[] { new { role = "Tester", agent = "claude" } } });
        var invalid = new JsonObject { ["role"] = "Tester", ["agent"] = "claude", ["ratioOf"] = JsonNode.Parse(json) };
        Assert.Contains((await rig.Refused("teams.setHireList", new { team, rows = new[] { invalid } })).Code, new[] { "bad_params", "bad_hire_list" });
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(40, 10)]
    public async Task Card1030_InclusiveBalanceBoundsRoundTrip(int count, int every)
    {
        await using var rig = await Rig.StartAsync();
        var team = (await rig.Call("teams.create", new { noRepo = true, name = "Alpha", managerCli = "claude", members = Array.Empty<object>(), hireList = Array.Empty<object>() }))!["teamId"]!.GetValue<long>();
        await rig.Call("teams.setHireList", new { team, rows = new object[] { new { role = "Developer", agent = "claude", count }, new { role = "Tester", agent = "claude", ratioOf = "DEVELOPER", ratioEvery = every } } });
        var rows = (await rig.Call("teams.hireList", new { team }))!.AsArray();
        Assert.Equal(count, rows[0]!["count"]!.GetValue<int>());
        Assert.Equal(every, rows[1]!["ratioEvery"]!.GetValue<int>());
        Assert.Equal("Developer", rows[1]!["ratioOf"]!.GetValue<string>());
    }

    public static TheoryData<string, object, string> BadBalances => new()
    {
        { "both", new { role = "Tester", agent = "claude", count = 1, ratioOf = "Developer", ratioEvery = 2 }, "the Tester row has both a count and a ratio; give one or the other" },
        { "count and ratioEvery", new { role = "Tester", agent = "claude", count = 1, ratioEvery = 2 }, "the Tester row has both a count and a ratio; give one or the other" },
        { "count 0", new { role = "Tester", agent = "claude", count = 0 }, "the Tester row's count must be from 1 to 40: 0 is not" },
        { "count -1", new { role = "Tester", agent = "claude", count = -1 }, "the Tester row's count must be from 1 to 40: -1 is not" },
        { "count 21", new { role = "Tester", agent = "claude", count = 41 }, "the Tester row's count must be from 1 to 40: 41 is not" },
        { "count huge", new { role = "Tester", agent = "claude", count = 10_000_000_000L }, "the Tester row's count must be from 1 to 40: 2147483647 is not" },
        { "every 0", new { role = "Tester", agent = "claude", ratioOf = "Developer", ratioEvery = 0 }, "the Tester row's ratio must be 1 per 1 to 10 Developer: 0 is not" },
        { "every 11", new { role = "Tester", agent = "claude", ratioOf = "Developer", ratioEvery = 11 }, "the Tester row's ratio must be 1 per 1 to 10 Developer: 11 is not" },
        { "ratioOf missing", new { role = "Tester", agent = "claude", ratioEvery = 2 }, "the Tester row's ratio needs the role it counts (ratioOf)" },
        { "ratioEvery missing", new { role = "Tester", agent = "claude", ratioOf = "Developer" }, "the Tester row's ratio needs how many Developer members each one is for (ratioEvery)" },
        { "itself", new { role = "Tester", agent = "claude", ratioOf = "tester", ratioEvery = 2 }, "the Tester row's ratio must count another role, not Tester itself" },
        { "not on the list", new { role = "Tester", agent = "claude", ratioOf = "Writer", ratioEvery = 2 }, "the Tester row's ratio counts Writer, which is not on this hire list (Developer, Tester)" },
        { "not a role", new { role = "Tester", agent = "claude", ratioOf = "Juggler", ratioEvery = 2 }, "the Tester row's ratio counts Juggler, which is not on this hire list (Developer, Tester)" },
    };

    [Theory]
    [MemberData(nameof(BadBalances))]
    public async Task ABadCountOrRatio_IsRefused_WithItsReason_AndTheListIsLeftAsItWas(string why, object row, string message)
    {
        Assert.NotEmpty(why); // the case's name, shown in the test's name
        await using var rig = await Rig.StartAsync();
        var team = (await rig.Call("teams.create", new { noRepo = true, name = "Alpha", managerCli = "claude", members = Array.Empty<object>(), hireList = Array.Empty<object>() }))!["teamId"]!.GetValue<long>();
        var before =new object[] { new { role = "Developer", agent = "codex", count = 3 } };
        await rig.Call("teams.setHireList", new { team, rows = before });
        var was = (await rig.Call("teams.hireList", new { team }))!.ToJsonString();

        var refused = await rig.Refused("teams.setHireList", new { team, rows = new[] { new { role = "Developer", agent = "codex" }, row } });
        Assert.Equal(("bad_hire_list", message), (refused.Code, refused.Message));
        Assert.Equal(was, (await rig.Call("teams.hireList", new { team }))!.ToJsonString());
        // The defaults and New team check the same way.
        Assert.Equal("bad_hire_list", (await rig.Refused("teams.setDefaults", new { hireList = new[] { new { role = "Developer", agent = "codex" }, row } })).Code);
        Assert.Equal("bad_hire_list", (await rig.Refused("teams.create", new { noRepo = true, name = "Beta", managerCli = "claude", members = Array.Empty<object>(), hireList = new[] { new { role = "Developer", agent = "codex" }, row } })).Code);
    }

    [Fact]
    public async Task ANonNumberCountOrRatioEvery_IsBadParams()
    {
        await using var rig = await Rig.StartAsync();
        var team = (await rig.Call("teams.create", new { noRepo = true, name = "Alpha", managerCli = "claude", members = Array.Empty<object>(), hireList = Array.Empty<object>() }))!["teamId"]!.GetValue<long>();
        Assert.Equal("bad_params", (await rig.Refused("teams.setHireList", new { team, rows = new object[] { new { role = "Tester", agent = "claude", count = "2" } } })).Code);
        Assert.Equal("bad_params", (await rig.Refused("teams.setHireList", new { team, rows = new object[] { new { role = "Tester", agent = "claude", count = 1.5 } } })).Code);
        Assert.Equal("bad_params", (await rig.Refused("teams.setHireList", new { team, rows = new object[] { new { role = "Developer", agent = "claude" }, new { role = "Tester", agent = "claude", ratioOf = "Developer", ratioEvery = true } } })).Code);
        Assert.Empty((await rig.Call("teams.hireList", new { team }))!.AsArray());
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("\t")]
    [InlineData("\r\n")]
    [InlineData("\u00a0")]
    [InlineData("\u3000")]
    [InlineData("\u2028")]
    [InlineData("\u200b")]
    public async Task Card1030_BlankRatioRoles_AreRefusedWithoutChangingState(string ratioOf)
    {
        await using var rig = await Rig.StartAsync();
        var team = (await rig.Call("teams.create", new { noRepo = true, name = "Alpha", managerCli = "claude", members = Array.Empty<object>(), hireList = Array.Empty<object>() }))!["teamId"]!.GetValue<long>();
        var list = (await rig.Call("teams.hireList", new { team }))!.ToJsonString();
        var defaults = (await rig.Call("teams.defaults"))!.ToJsonString();
        var teams = (await rig.Call("teams.list"))!.ToJsonString();
        foreach (var rows in new[] {
            new object[] { new { role = "Developer", agent = "claude" }, new { role = "Tester", agent = "claude", ratioOf } },
            new object[] { new { role = "Developer", agent = "claude" }, new { role = "Tester", agent = "claude", ratioOf, ratioEvery = 2 } } })
        {
            foreach (var call in new (string Method, object Args)[] {
                ("teams.setHireList", new { team, rows }),
                ("teams.setDefaults", new { hireList = rows }),
                ("teams.create", new { noRepo = true, name = "Beta", managerCli = "claude", members = Array.Empty<object>(), hireList = rows }) })
            {
                var refused = await rig.Refused(call.Method, call.Args);
                if (ratioOf == "\u200b")
                {
                    Assert.Equal("bad_hire_list", refused.Code);
                    Assert.Equal(rows.Length == 2 && rows[1].GetType().GetProperty("ratioEvery") is not null
                        ? "the Tester row's ratio counts \u200b, which is not on this hire list (Developer, Tester)"
                        : "the Tester row's ratio needs how many \u200b members each one is for (ratioEvery)", refused.Message);
                }
                else
                    Assert.Equal(("bad_params", "the Tester hire list row's ratioOf must name a role"), (refused.Code, refused.Message));
                Assert.Equal(list, (await rig.Call("teams.hireList", new { team }))!.ToJsonString());
                Assert.Equal(defaults, (await rig.Call("teams.defaults"))!.ToJsonString());
                Assert.Equal(teams, (await rig.Call("teams.list"))!.ToJsonString());
            }
        }
    }

    [Fact]
    public async Task Card1030_RatioRoleUsesListSpelling_AndNumberErrorsNameTheRow()
    {
        await using var rig = await Rig.StartAsync();
        var team = (await rig.Call("teams.create", new { noRepo = true, name = "Alpha", managerCli = "claude", members = Array.Empty<object>(), hireList = Array.Empty<object>() }))!["teamId"]!.GetValue<long>();
        var rows = new object[] { new { role = "Developer", agent = "claude" }, new { role = "Tester", agent = "claude", ratioOf = "developer", ratioEvery = 2 } };
        await rig.Call("teams.setHireList", new { team, rows });
        Assert.Equal("Developer", (await rig.Call("teams.hireList", new { team }))![1]!["ratioOf"]!.GetValue<string>());
        await rig.Call("teams.setDefaults", new { hireList = rows });
        Assert.Equal("Developer", (await rig.Call("teams.defaults"))!["hireList"]![1]!["ratioOf"]!.GetValue<string>());
        var beta = (await rig.Call("teams.create", new { noRepo = true, name = "Beta", managerCli = "claude", members = Array.Empty<object>(), hireList = rows }))!["teamId"]!.GetValue<long>();
        Assert.Equal("Developer", (await rig.Call("teams.hireList", new { team = beta }))![1]!["ratioOf"]!.GetValue<string>());
        foreach (var key in new[] { "count", "ratioEvery" })
        {
            var row = new Dictionary<string, object> { ["role"] = "Tester", ["agent"] = "claude", [key] = true };
            var refused = await rig.Refused("teams.setHireList", new { team, rows = new[] { row } });
            Assert.Equal(("bad_params", $"the Tester hire list row's {key} must be a whole number"), (refused.Code, refused.Message));
        }
    }

    public static TheoryData<string, object> NonTextRatioOfs => new()
    {
        { "number", 5 },
        { "true", true },
        { "false", false },
        { "object", new { } },
        { "array", Array.Empty<object>() },
    };

    // Card 1049: ratioOf that is not text was read as unset and the row saved with no setting.
    [Theory]
    [MemberData(nameof(NonTextRatioOfs))]
    public async Task ANonTextRatioOf_IsBadParams_OnEveryPath_AndNothingIsSaved(string why, object ratioOf)
    {
        Assert.NotEmpty(why);
        await using var rig = await Rig.StartAsync();
        var team = (await rig.Call("teams.create", new { noRepo = true, name = "Alpha", managerCli = "claude", members = Array.Empty<object>(), hireList = Array.Empty<object>() }))!["teamId"]!.GetValue<long>();
        await rig.Call("teams.setHireList", new { team, rows = new object[] { new { role = "Developer", agent = "codex", count = 3 } } });
        var was = (await rig.Call("teams.hireList", new { team }))!.ToJsonString();
        var defaultsWere = (await rig.Call("teams.defaults"))!.ToJsonString();
        var teamsWere = (await rig.Call("teams.list"))!.ToJsonString();
        object[] Rows(object of) => [new { role = "Developer", agent = "claude" }, new { role = "Tester", agent = "claude", ratioOf = of }];

        // Alone and with ratioEvery: refused before the bus, so it can never become "no setting".
        foreach (var rows in new[] { Rows(ratioOf), new object[] { new { role = "Developer", agent = "claude" }, new { role = "Tester", agent = "claude", ratioOf, ratioEvery = 2 } } })
        {
            var refused = await rig.Refused("teams.setHireList", new { team, rows });
            Assert.Equal(("bad_params", "the Tester hire list row's ratioOf must be text (a role's name)"), (refused.Code, refused.Message));
            Assert.Equal("bad_params", (await rig.Refused("teams.setDefaults", new { hireList = rows })).Code);
            Assert.Equal("bad_params", (await rig.Refused("teams.create", new { noRepo = true, name = "Beta", managerCli = "claude", members = Array.Empty<object>(), hireList = rows })).Code);
        }
        Assert.Equal(was, (await rig.Call("teams.hireList", new { team }))!.ToJsonString());
        Assert.Equal(defaultsWere, (await rig.Call("teams.defaults"))!.ToJsonString());
        Assert.Equal(teamsWere, (await rig.Call("teams.list"))!.ToJsonString());
    }

    public static TheoryData<string, string> BlankRatioOfs => new()
    {
        { "empty", "" },
        { "two spaces", "  " },
        { "tab", "\t" },
        { "space", " " },
        { "NBSP", " " },
        { "ideographic space", "　" },
        { "CR LF", "\r\n" },
    };

    // Card 1058: a blank ratioOf string was saved as unset (the bus trims it to null).
    [Theory]
    [MemberData(nameof(BlankRatioOfs))]
    public async Task ABlankRatioOf_IsBadParams_OnEveryPath_AndNothingIsSaved(string why, string ratioOf)
    {
        Assert.NotEmpty(why);
        await using var rig = await Rig.StartAsync();
        var team = (await rig.Call("teams.create", new { noRepo = true, name = "Alpha", managerCli = "claude", members = Array.Empty<object>(), hireList = Array.Empty<object>() }))!["teamId"]!.GetValue<long>();
        await rig.Call("teams.setHireList", new { team, rows = new object[] { new { role = "Developer", agent = "codex", count = 3 } } });
        var was = (await rig.Call("teams.hireList", new { team }))!.ToJsonString();
        var defaultsWere = (await rig.Call("teams.defaults"))!.ToJsonString();
        var teamsWere = (await rig.Call("teams.list"))!.ToJsonString();

        // Alone and with ratioEvery 2.
        foreach (var rows in new[]
        {
            new object[] { new { role = "Developer", agent = "claude" }, new { role = "Tester", agent = "claude", ratioOf } },
            new object[] { new { role = "Developer", agent = "claude" }, new { role = "Tester", agent = "claude", ratioOf, ratioEvery = 2 } },
        })
        {
            var expected = ("bad_params", "the Tester hire list row's ratioOf must name a role");
            var refused = await rig.Refused("teams.setHireList", new { team, rows });
            Assert.Equal(expected, (refused.Code, refused.Message));
            refused = await rig.Refused("teams.setDefaults", new { hireList = rows });
            Assert.Equal(expected, (refused.Code, refused.Message));
            refused = await rig.Refused("teams.create", new { noRepo = true, name = "Beta", managerCli = "claude", members = Array.Empty<object>(), hireList = rows });
            Assert.Equal(expected, (refused.Code, refused.Message));
        }
        Assert.Equal(was, (await rig.Call("teams.hireList", new { team }))!.ToJsonString());
        Assert.Equal(defaultsWere, (await rig.Call("teams.defaults"))!.ToJsonString());
        Assert.Equal(teamsWere, (await rig.Call("teams.list"))!.ToJsonString());
    }

    // Card 1058: a ratioOf with spaces around a role, or in another case, still saves in the list's spelling.
    [Theory]
    [InlineData(" Developer ")]
    [InlineData("developer")]
    public async Task APaddedOrOtherCaseRatioOf_SavesInTheListsSpelling_OnEveryPath(string ratioOf)
    {
        await using var rig = await Rig.StartAsync();
        var team = (await rig.Call("teams.create", new { noRepo = true, name = "Alpha", managerCli = "claude", members = Array.Empty<object>(), hireList = Array.Empty<object>() }))!["teamId"]!.GetValue<long>();
        var rows = new object[] { new { role = "Developer", agent = "claude" }, new { role = "Tester", agent = "claude", ratioOf, ratioEvery = 2 } };
        HireListRow[] ratio = [new("Developer", "claude", null), new("Tester", "claude", null, null, "Developer", 2)];

        await rig.Call("teams.setHireList", new { team, rows });
        var beta = (await rig.Call("teams.create", new { noRepo = true, name = "Beta", managerCli = "claude", members = Array.Empty<object>(), hireList = rows }))!["teamId"]!.GetValue<long>();
        using (var store = rig.Db.OpenStore())
        {
            Assert.Equal(ratio, store.HireList(team));
            Assert.Equal(ratio, store.HireList(beta));
        }
        await rig.Call("teams.setDefaults", new { hireList = rows });
        var tester = (await rig.Call("teams.defaults"))!["hireList"]![1]!;
        Assert.Equal(("Developer", 2), (tester["ratioOf"]!.GetValue<string>(), tester["ratioEvery"]!.GetValue<int>()));
    }

    [Fact]
    public async Task ANullRatioOf_IsStillUnset_AndAValidRatioStillSaves_OnEveryPath()
    {
        await using var rig = await Rig.StartAsync();
        var team = (await rig.Call("teams.create", new { noRepo = true, name = "Alpha", managerCli = "claude", members = Array.Empty<object>(), hireList = Array.Empty<object>() }))!["teamId"]!.GetValue<long>();
        var withNull = new object[] { new { role = "Developer", agent = "claude" }, new { role = "Tester", agent = "claude", ratioOf = (string?)null } };
        var withRatio = new object[] { new { role = "Developer", agent = "claude" }, new { role = "Tester", agent = "claude", ratioOf = "Developer", ratioEvery = 2 } };
        HireListRow[] plain = [new("Developer", "claude", null), new("Tester", "claude", null)];
        HireListRow[] ratio = [new("Developer", "claude", null), new("Tester", "claude", null, null, "Developer", 2)];

        await rig.Call("teams.setHireList", new { team, rows = withNull });
        using (var store = rig.Db.OpenStore()) Assert.Equal(plain, store.HireList(team));
        await rig.Call("teams.setHireList", new { team, rows = withRatio });
        using (var store = rig.Db.OpenStore()) Assert.Equal(ratio, store.HireList(team));

        var beta = (await rig.Call("teams.create", new { noRepo = true, name = "Beta", managerCli = "claude", members = Array.Empty<object>(), hireList = withNull }))!["teamId"]!.GetValue<long>();
        var gamma = (await rig.Call("teams.create", new { noRepo = true, name = "Gamma", managerCli = "claude", members = Array.Empty<object>(), hireList = withRatio }))!["teamId"]!.GetValue<long>();
        using (var store = rig.Db.OpenStore())
        {
            Assert.Equal(plain, store.HireList(beta));
            Assert.Equal(ratio, store.HireList(gamma));
        }

        await rig.Call("teams.setDefaults", new { hireList = withNull });
        var unset = (await rig.Call("teams.defaults"))!["hireList"]![1]!.AsObject();
        Assert.Equal("Tester", unset["role"]!.GetValue<string>());
        Assert.DoesNotContain(unset, p => p.Key is "count" or "ratioOf" or "ratioEvery");
        await rig.Call("teams.setDefaults", new { hireList = withRatio });
        var tester = (await rig.Call("teams.defaults"))!["hireList"]![1]!;
        Assert.Equal(("Developer", 2), (tester["ratioOf"]!.GetValue<string>(), tester["ratioEvery"]!.GetValue<int>()));
    }

    [Fact]
    public async Task TheHiringTool_ShowsEachRowsSetting_AndNothingForARowWithout()
    {
        string hiring = "";
        await using var rig = await ManagerRunAsync(
            async (r, teamId) => await r.Call("teams.setHireList", new
            {
                team = teamId,
                rows = new object[]
                {
                    new { role = "Developer", agent = "codex", model = "gpt-5", count = 2 },
                    new { role = "Tester", agent = "claude", ratioOf = "Developer", ratioEvery = 3 },
                    new { role = "Reviewer", agent = "claude" },
                },
            }),
            async run => hiring = (await Tool(run, "hiring", new { })).Text);

        var rows = JsonNode.Parse(hiring)!["hireList"]!.AsArray();
        Assert.Equal("count: 2", rows[0]!["setting"]!.GetValue<string>());
        Assert.Equal("1 per 3 Developer", rows[1]!["setting"]!.GetValue<string>());
        Assert.False(rows[2]!.AsObject().ContainsKey("setting"));
        Assert.Contains("\"agent\":\"codex\",\"model\":\"gpt-5\",\"ready\":true", hiring); // the row's shape is as before
        Assert.Contains("\"1 per N <Role>\" is one for every N busy members of that role", JsonNode.Parse(hiring)!["rule"]!.GetValue<string>());

        // A list with no settings shows no setting and no extra rule text.
        var plain = "";
        await using var rig2 = await ManagerRunAsync(
            async (r, teamId) => await r.Call("teams.setHireList", new { team = teamId, rows = new object[] { new { role = "Developer", agent = "codex" } } }),
            async run => plain = (await Tool(run, "hiring", new { })).Text);
        Assert.DoesNotContain("setting", plain);
    }

    [Fact]
    public void ADatabaseAt0082_GainsTheColumns_AndItsRowsReadWithNoSetting()
    {
        var dir = Directory.CreateTempSubdirectory("yawble-db-").FullName;
        var cs = $"Data Source={Path.Combine(dir, "old.db")};Pooling=False";
        try
        {
            using (var c = new Microsoft.Data.Sqlite.SqliteConnection(cs))
            {
                c.Open();
                Sql(c, "PRAGMA foreign_keys=ON; CREATE TABLE schema_migrations (name TEXT PRIMARY KEY NOT NULL, applied_at TEXT NOT NULL) STRICT;");
                foreach (var name in Yawble.Core.Storage.SchemaMigrator.Available.Where(n => string.CompareOrdinal(n, "0083") < 0))
                {
                    using var stream = typeof(Yawble.Core.Storage.SchemaMigrator).Assembly.GetManifestResourceStream("Yawble.Core.Migrations." + name + ".sql")!;
                    var sql = new StreamReader(stream).ReadToEnd();
                    // the migrator's way: a table rebuild runs with foreign keys off
                    var keysOff = sql.StartsWith(Yawble.Core.Storage.SchemaMigrator.ForeignKeysOffMarker, StringComparison.Ordinal);
                    if (keysOff) Sql(c, "PRAGMA foreign_keys=OFF;");
                    Sql(c, sql + $"\nINSERT INTO schema_migrations (name, applied_at) VALUES ('{name}', '2026-12-01T00:00:00Z');");
                    if (keysOff) Sql(c, "PRAGMA foreign_keys=ON;");
                }
            }
            long team;
            using (var c = new Microsoft.Data.Sqlite.SqliteConnection(cs))
            {
                c.Open();
                // The team goes in as a database of that age held it: the store's CreateTeam needs later tables.
                using (var insert = c.CreateCommand())
                {
                    insert.CommandText = "INSERT INTO teams (name, created_at) VALUES ('Alpha', '2026-12-01T00:00:00Z') RETURNING id;";
                    team = (long)insert.ExecuteScalar()!;
                }
                Sql(c, $"INSERT INTO team_hire_list (team_id, role, agent, model, position) VALUES ({team}, 'Developer', 'codex', 'gpt-5', 0), ({team}, 'Tester', 'claude', NULL, 1);");
            }
            Assert.Contains("0083_hire_list_balance", Yawble.Core.Storage.SchemaMigrator.Migrate(cs));
            using (var store = new BusStore(cs))
                Assert.Equal([new HireListRow("Developer", "codex", "gpt-5"), new HireListRow("Tester", "claude", null)], store.HireList(team));
            using (var c = new Microsoft.Data.Sqlite.SqliteConnection(cs))
            {
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = "SELECT group_concat(name || ':' || type || ':' || \"notnull\", ',') FROM pragma_table_info('team_hire_list') WHERE name IN ('hire_count', 'ratio_of', 'ratio_every');";
                Assert.Equal("hire_count:INTEGER:0,ratio_of:TEXT:0,ratio_every:INTEGER:0", cmd.ExecuteScalar());
                // The ranges hold in the table too.
                cmd.CommandText = "UPDATE team_hire_list SET hire_count = 41 WHERE role = 'Developer';";
                Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => cmd.ExecuteNonQuery());
                cmd.CommandText = "UPDATE team_hire_list SET ratio_every = 0 WHERE role = 'Tester';";
                Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => cmd.ExecuteNonQuery());
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            TestFiles.DeleteTree(dir);
        }

        static void Sql(Microsoft.Data.Sqlite.SqliteConnection c, string sql)
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }
    }

    // ---------------------------------------------------------------- the Manager's guidance

    [Fact]
    public void TheManagerSkill_OffersTheParallelWorkGuidance_AndTheHiringSkillTheHireList()
    {
        var manager = SkillCatalog.BuiltIns.Single(s => s.Name == "manager").Body;
        Assert.DoesNotContain("fewest", manager);
        Assert.Contains("Split the work into independent cards that do not share files", manager);
        Assert.Contains("hire as many members of a\n     role as there are independent cards for that role ready now", manager.Replace("\r\n", "\n"));
        Assert.Contains("run-slot limit (`status` shows it)", manager);
        Assert.Contains("heavy-work lease", manager);
        Assert.Contains("Do not hire a member there is no card for yet", manager);
        Assert.Contains("keep them in order rather\n     than adding people", manager.Replace("\r\n", "\n"));
        Assert.Contains("Verify cards", manager); // the rest of the skill stays

        var hiring = SkillCatalog.BuiltIns.Single(s => s.Name == "hiring").Body;
        Assert.Contains("hire list", hiring);
        Assert.Contains("`role`", hiring);
        Assert.DoesNotContain("Most tasks need one developer and one tester", hiring);
    }

    [Fact]
    public void TheHiringAndManagerSkills_CountTestersForVerifyCards_AndRebalanceATesterQueue()
    {
        static string Flat(string s) => System.Text.RegularExpressions.Regex.Replace(s, @"\s+", " ");
        var hiring = Flat(SkillCatalog.BuiltIns.Single(s => s.Name == "hiring").Body);
        foreach (var needle in new[]
                 {
                     "Count the verify cards too: each build card makes a verify card, plus a re-verify after every FAIL.",
                     "Hire one tester for every 2-3 developers busy at once, and at least one tester whenever any verify card is planned.",
                     "Never have more developers busy than the testers can verify",
                     "The same rule holds for a reviewer, or any role on the hire list that checks and closes other members' cards.",
                     "When the hire list sets a count or a ratio for a role, follow it instead",
                     "\"count: 2\"", "\"1 per 3 Developer\"",
                 })
        {
            Assert.Contains(needle, hiring);
        }

        var manager = Flat(SkillCatalog.BuiltIns.Single(s => s.Name == "manager").Body);
        foreach (var needle in new[]
                 {
                     "Count testers for the verify cards: each build card makes one, plus a re-verify after a FAIL.",
                     "One tester for every 2-3 developers busy at once, at least one whenever a verify card is planned",
                     "On each wake and when planning, look at the queues: if a tester (or whichever role closes cards) has 2 or more cards queued while developers are idle",
                     "a deliverable's waiting on a teammate passes about a third of its time",
                     "hire another tester (within the hire list and the run slots)",
                     "give an idle developer work that overlaps no one's files and needs no verify",
                     "Never have a developer verify its own card.",
                     "`status`, the Team page and your wake digest show a bottleneck line",
                     "\"TesterWren has 4 cards queued; 5 developers idle: hire a tester?\"",
                     "the deliverable's time split names who was waited on most",
                 })
        {
            Assert.Contains(needle, manager);
        }
    }
}
