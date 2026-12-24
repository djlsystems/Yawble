using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Agents;
using Yawble.Core.Agents.Profiles;
using Yawble.Core.Bus;
using Yawble.Core.Concierge;
using Yawble.Core.Gateway;
using Yawble.Core.Launch;
using Yawble.Core.Ops;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Launch;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Agents;

/// <summary>
/// Where the agent that is not offered is left out of what a person is offered (hiring, Health, the Concierge's automatic
/// choice, the "is not an agent" lists), and where it is still found (a hire-list row, a member, a role, a saved default).
/// Fakes only.
/// </summary>
public class NotOfferedWhereOfferedTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly IReadOnlyList<AgentChoice> Everything =
    [
        new("claude", true, "installed and signed in"), new("grok", true, "installed and signed in"),
        new("grok-unified", true, "installed and signed in"), new("antigravity", true, "installed and signed in"),
    ];

    private static async Task<(string Text, bool Error)> Tool(RunContext run, string tool, object args)
    {
        var body = new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = System.Text.Json.JsonSerializer.SerializeToNode(args) },
        };
        var reply = await new McpBusServer(run).HandleAsync(Encoding.UTF8.GetBytes(body.ToJsonString()), Ct);
        var result = JsonNode.Parse(reply.Json!)!["result"]!;
        return (result["content"]![0]!["text"]!.GetValue<string>(), result["isError"]!.GetValue<bool>());
    }

    /// <summary>A team "Alpha" whose Manager runs <paramref name="script"/> once, after <paramref name="setUp"/>.</summary>
    private static async Task ManagerRunAsync(Func<BusEngine, AgentProfileStore, long, Task> setUp, Func<RunContext, Task> script)
    {
        using var db = new TempDb();
        var store = new AgentProfileStore(db.ConnectionString, new AgentChangeLog(db.ConnectionString));
        NotOfferedAgentTests.OnTheHidden(db, store, "Mine");
        NotOfferedAgentTests.OnTheHidden(db, store, "My Agy", "antigravity");
        var done = new TaskCompletionSource();
        var runner = new ScriptedRunner();
        runner.On("Alpha/Manager", async (run, _) =>
        {
            try { await script(run); done.TrySetResult(); }
            catch (Exception e) { done.TrySetException(e); }
            return RunResult.Ok;
        });
        await using var bus = new BusEngine(db.OpenStore(), runner, new BusOptions
        {
            SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false,
            AvailableAgents = _ => Task.FromResult(Everything),
        })
        { AgentResolver = store };
        await bus.StartAsync(Ct);
        var team = await bus.CreateTeamAsync("Alpha", ct: Ct);
        await setUp(bus, store, team);
        await bus.PersonTellAsync("Alpha", "Manager", "go", ct: Ct);
        await done.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
    }

    [Fact]
    public async Task TheHiringToolOffersNeitherTheBuiltInNorACustomAgentOnIt_AndAHireNamingThemIsRefusedWithTheNotice()
    {
        await ManagerRunAsync((_, _, _) => Task.CompletedTask, async run =>
        {
            var offer = await run.HiringOfferAsync(Ct);
            Assert.Equal(["claude", "grok"], offer.Agents.Select(a => a.Cli).Order());
            Assert.DoesNotContain(await run.HiringAsync(Ct), a => a.Cli is "grok-unified" or "Mine" or "antigravity" or "My Agy");

            foreach (var (asked, notice) in new[]
                     {
                         ("grok-unified", AgentClis.GrokUnifiedNotice), ("Mine", AgentClis.GrokUnifiedNotice),
                         (" Antigravity ", "Yawble does not support Antigravity."), ("my agy", "Yawble does not support Antigravity."),
                     })
            {
                var refused = await Tool(run, "hire", new { name = "Developer Dana", cli = asked, job = "Developer: x" });
                Assert.True(refused.Error);
                Assert.Contains(notice, refused.Text);
            }
            var ok = await Tool(run, "hire", new { name = "Developer Dana", cli = "grok", job = "Developer: x" });
            Assert.False(ok.Error, ok.Text);
        });
    }

    [Fact]
    public async Task AHireListRowThatAlreadyNamesIt_KeepsItsReadiness_AndHiresFromTheRow()
    {
        await ManagerRunAsync(
            async (bus, _, team) => await bus.SetHireListAsync(team, [new HireListRow("Developer", "grok-unified", null)], Ct),
            async run =>
            {
                var offer = await run.HiringOfferAsync(Ct);
                var row = Assert.Single(offer.HireList);
                Assert.Equal(("grok-unified", true), (row.Agent, row.Ready));
                Assert.DoesNotContain(offer.Agents, a => a.Cli == "grok-unified");
                var hired = await Tool(run, "hire", new { role = "Developer", name = "Developer Dana" });
                Assert.False(hired.Error, hired.Text);
                Assert.Contains("grok-unified", hired.Text);
            });
    }

    [Fact]
    public async Task SavingAMemberOrARoleThatHasIt_IsAccepted_AndTheListsInTheRefusalLeaveItOut()
    {
        using var db = new TempDb();
        var store = new AgentProfileStore(db.ConnectionString, new AgentChangeLog(db.ConnectionString));
        NotOfferedAgentTests.OnTheHidden(db, store, "Mine");
        await using var bus = new BusEngine(db.OpenStore(), new UnavailableRunner(), new BusOptions { IdleOffer = false }) { AgentResolver = store };
        await bus.StartAsync(Ct);
        var team = await bus.CreateTeamAsync("Alpha", ct: Ct);
        var ada = await bus.AddMemberAsync(team, "Ada", "grok-unified", Ct);
        Assert.Equal("grok-unified", ada.Cli);
        var saved = await bus.UpdateMemberAsync(ada.Id, "grok-unified", "keep", "", "default", Ct);
        Assert.Equal("grok-unified", saved.Cli);
        Assert.Equal("Mine", (await bus.AddMemberAsync(team, "Bea", "Mine", Ct)).Cli);
        Assert.Equal("grok-unified", (await bus.SaveRoleAsync(new RoleRow("Pilot", "Flies.", "grok-unified", null), null, Ct)).Agent);
        await bus.SetHireListAsync(team, [new HireListRow("Pilot", "grok-unified", null)], Ct);

        // The lookups still find it; the lists a person reads leave it out.
        Assert.Equal("grok-unified", store.Canonical("grok-unified"));
        Assert.Equal(AgentCli.GrokUnified, store.Resolve("grok-unified").Cli);
        var refused = await Assert.ThrowsAsync<BusRefusal>(() => bus.AddMemberAsync(team, "Cy", "nope", Ct));
        Assert.Contains("is not an agent (", refused.Message);
        Assert.DoesNotContain("grok-unified", refused.Message);
        Assert.Contains("Mine", refused.Message);
        var thrown = Assert.Throws<ArgumentException>(() => store.Resolve("nope"));
        Assert.DoesNotContain("grok-unified", thrown.Message);
        Assert.DoesNotContain("grok-unified", Assert.Throws<ArgumentException>(() => AgentClis.Parse("nope")).Message);
    }

    [Fact]
    public async Task TheConciergeKeepsASavedDefaultOnIt_ButNeverChoosesItItself()
    {
        using var db = new TempDb();
        await using var bus = new BusEngine(db.OpenStore(), new UnavailableRunner());
        await bus.StartAsync(Ct);
        var service = new ConciergeService(new ConciergeStore(db.ConnectionString), bus,
            (_, _) => Task.FromResult(new LaunchOutcome("r-x", RunEnd.StartFailed, "fake", null, [])),
            new RunRegistry(), new AppEvents(), (_, _, _) => Task.FromResult<JsonNode?>(null), _ => Task.FromResult("grok-unified"), null)
        {
            AvailableAgents = _ => Task.FromResult<IReadOnlyList<AgentChoice>>([new("grok-unified", true, "ready"), new("claude", true, "ready")]),
        };
        // Nothing saved: the automatic choice skips it, though it comes first and is ready.
        var automatic = await service.DispatchAsync("concierge.defaults", null, Ct);
        Assert.Equal("claude", (string?)automatic!["effectiveAgent"]);

        // A saved default that already names it keeps working.
        await service.DispatchAsync("concierge.setDefaults", new JsonObject { ["defaultAgent"] = "grok-unified" }, Ct);
        var saved = await service.DispatchAsync("concierge.defaults", null, Ct);
        Assert.Equal("grok-unified", (string?)saved!["savedAgent"]);
        Assert.Equal("grok-unified", (string?)saved["effectiveAgent"]);
        Assert.Null(saved["fallbackReason"]);
    }

    [Fact]
    public async Task TheConciergeWithNoReadinessList_SkipsItAsTheAutomaticDefault()
    {
        using var db = new TempDb();
        await using var bus = new BusEngine(db.OpenStore(), new UnavailableRunner());
        await bus.StartAsync(Ct);
        var service = new ConciergeService(new ConciergeStore(db.ConnectionString), bus,
            (_, _) => Task.FromResult(new LaunchOutcome("r-x", RunEnd.StartFailed, "fake", null, [])),
            new RunRegistry(), new AppEvents(), (_, _, _) => Task.FromResult<JsonNode?>(null), _ => Task.FromResult("grok-unified"), null);
        var automatic = await service.DispatchAsync("concierge.defaults", null, Ct);
        Assert.Null(automatic!["effectiveAgent"]);
        Assert.NotNull(automatic["fallbackReason"]);
    }

    private sealed class NoSystem : IDoctorSystem
    {
        public string QuickCheck() => "ok";
        public IReadOnlyList<string> AppliedMigrations() => [];
        public IReadOnlyList<string> ShippedMigrations() => [];
        public long FreeBytesOnDataDrive() => long.MaxValue;
        public IReadOnlyDictionary<string, long> TeamFolderSizes() => new Dictionary<string, long>();
        public long LogBytes() => 0;
        public SandboxState Sandbox() => new(null, "done", null, null);
        public LinkState Link() => new("off", null);
    }

    [Fact]
    public async Task TheAgentsHealthCheck_LeavesItOut_OnEverySystemsFake()
    {
        var found = new[]
        {
            new DetectedCli("grok-unified", true, "/usr/bin/grok", "/opt/grok/grok", "2.0.9", "other", [], [], [], "install it"),
            new DetectedCli("claude", false, null, null, null, "other", [], [], [], "install it"),
        };
        var doctor = new DoctorService(new NoSystem(), null, new FakeCliDetector(found), null, null, null);
        var check = await doctor.CheckAgentsAsync(Ct);
        Assert.DoesNotContain("grok-unified", check.Detail);
        Assert.Contains("claude", check.Detail);
    }
}
