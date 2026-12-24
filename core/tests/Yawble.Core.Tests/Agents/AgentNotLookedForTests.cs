using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Agents;
using Yawble.Core.Agents.Profiles;
using Yawble.Core.Bus;
using Yawble.Core.Concierge;
using Yawble.Core.Ipc;
using Yawble.Core.Launch;
using Yawble.Core.Link;
using Yawble.Core.Ops;
using Yawble.Core.Policy;
using Yawble.Core.Provenance;
using Yawble.Core.Sandboxing;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Launch;
using Yawble.Core.Tests.Policy;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Agents;

/// <summary>
/// Nothing looks for an agent that does not run (Antigravity) on this computer: no detection, version, models, install, update or
/// sign-in, by its id or through a custom agent based on it. What a person has set to it is kept, and read, as it is. Fakes only.
/// </summary>
public sealed class AgentNotLookedForTests : IDisposable
{
    private const string Notice = "Yawble does not support Antigravity.";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TempDb _db = new();
    private readonly AgentProfileStore _profiles;
    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-notlooked-").FullName;

    public AgentNotLookedForTests()
    {
        _profiles = new AgentProfileStore(_db.ConnectionString, new AgentChangeLog(_db.ConnectionString));
        NotOfferedAgentTests.OnTheHidden(_db, _profiles, "My Agy", "antigravity");
    }

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private sealed class FakeTerminal : IUpdateTerminal
    {
        public int Opened { get; private set; }
        public void Open(string title, IReadOnlyList<string> command) => Opened++;
    }

    private sealed class NoRunner : ICliProcessRunner
    {
        public Task<CliProbeResult> RunAsync(CliProbeCommand command, CancellationToken ct) => throw new InvalidOperationException("no CLI may run");
    }

    private sealed class QuietSystem : IDoctorSystem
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

    private BusEngine Engine(string? root = null, TempDb? db = null) =>
        new(new BusStore((db ?? _db).ConnectionString) { AppDataRoot = root }, new ScriptedRunner(), new BusOptions { SafetyPoll = TimeSpan.FromSeconds(30), IdleOffer = false })
        { AgentResolver = db is null ? _profiles : null, DrainPoll = TimeSpan.FromMilliseconds(10), TeamBundler = new NoBundler() };

    private sealed class NoBundler : ITeamRepoBundler
    {
        public RepoBundleInfo Bundle(string repoPath, string bundleFile) => throw new NotSupportedException();
        public void Restore(string bundleFile, string destPath, string? fromPart, string? toPart) => throw new NotSupportedException();
    }

    // ------------------------------------------------------------------ not looked for

    [Fact]
    public async Task DetectionNeitherFindsItNorStartsIt_ThoughItIsInstalled()
    {
        var f = new FakeHost(TargetOs.Linux, "/home/u").OnPath("/usr/bin", "/home/u/.local/bin")
            .File("/home/u/.local/bin/agy", FakeHost.Elf).File("/usr/bin/agy", FakeHost.Elf).File("/usr/bin/claude", FakeHost.Elf);
        var registry = new CliDetectorRegistry(CliDetectorRegistry.Default, f.Host);

        Assert.DoesNotContain(await registry.DetectAllAsync(Ct), d => d.CliId == "antigravity");
        Assert.Null(await registry.DetectOneAsync("antigravity", Ct));
        Assert.NotEmpty(f.Probes);
        Assert.DoesNotContain(f.Probes, p => p.FileName.Contains("agy", StringComparison.Ordinal));
        Assert.DoesNotContain(f.Reads, r => r.Contains("agy", StringComparison.Ordinal) || r.Contains(".gemini", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ItsSettingsAreNotRead_AndItIsNotAskedForItsModels()
    {
        var file = Path.Combine(_dir, ".gemini", "antigravity-cli", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, """{ "model": "gemini-3-pro" }""");
        Assert.Null(new CliModelSettings(_dir, _ => null).DefaultModel(AgentCli.Antigravity));
        var listing = new CliModelListing(_dir, _ => null, new NoRunner(), _ => throw new InvalidOperationException("its program may not be looked for"));
        Assert.Null(await listing.ListAsync(AgentCli.Antigravity, Ct));
    }

    [Theory]
    [InlineData("antigravity")]
    [InlineData("My Agy")]
    public async Task TheCallsThatWouldLookForIt_AreRefusedWithTheNotice_AndTheStoredOnesStillAnswer(string cli)
    {
        var clis = new FakeCliDetector(TestClis.Found("antigravity", "agy.exe", [], []));
        await using var kit = await LaunchKit.StartAsync(clis: clis);
        await kit.Bus.AddMemberAsync("alpha", "ada", "antigravity", Ct);
        var terminal = new FakeTerminal();
        var rpc = new AgentInfoRpc(kit.Launcher, kit.Defaults, new ModelCatalog(), clis, kit.Records, new SqliteMemberDirectory(kit.Db.ConnectionString), terminal, _profiles);
        using var _ = Actor.Use(Actor.Window);
        async Task Refused(string method, JsonObject p)
        {
            var e = await Assert.ThrowsAsync<RpcException>(() => rpc.DispatchAsync(method, p, Ct));
            Assert.Equal((method, "not_offered", Notice), (method, e.Code, e.Message));
        }

        foreach (var method in new[] { "agents.commandLine", "agents.models", "agents.versionStatus", "agents.checkForUpdates", "agents.install", "agents.update", "agents.signIn" })
            await Refused(method, new JsonObject { ["cli"] = cli });
        await Refused("agents.commandLine", new JsonObject { ["cli"] = cli, ["argsBefore"] = new JsonArray() });
        await Refused("agents.commandLine", new JsonObject { ["team"] = "alpha", ["member"] = "ada" });
        Assert.Equal(0, clis.Calls);
        Assert.Equal(0, terminal.Opened);

        // What is only stored: its default model, a member's model, and its old runs.
        await rpc.DispatchAsync("agents.setDefaultModel", new JsonObject { ["cli"] = "antigravity", ["model"] = "gemini-3-pro" }, Ct);
        Assert.Equal("gemini-3-pro", (string?)(await rpc.DispatchAsync("agents.defaultModels", null, Ct))!["antigravity"]);
        Assert.Equal("gemini-3-pro", (string?)(await rpc.DispatchAsync("agents.resolveModel", new JsonObject { ["team"] = "alpha", ["member"] = "ada" }, Ct))!["model"]);
        kit.Records.Started("r-old", null, "alpha", "ada", "antigravity", "headless", "fake");
        kit.Records.RanWith("r-old", "antigravity", "gemini-3-pro", ModelSources.Member, "1.5.2", ["agy", "-p"]);
        var old = Assert.Single((await rpc.DispatchAsync("agents.runRecords", new JsonObject { ["team"] = "alpha", ["member"] = "ada" }, Ct))!.AsArray())!;
        Assert.Equal(("antigravity", "gemini-3-pro", "1.5.2"), ((string?)old["cli"], (string?)old["model"], (string?)old["cliVersion"]));
    }

    [Theory]
    [InlineData("antigravity")]
    [InlineData("My Agy")]
    public void AnOldRunsUsage_StaysReadable(string cli)
    {
        var records = new RunRecordStore(_db.ConnectionString);
        records.Started("r-old", null, "alpha", "ada", "antigravity", "headless", "fake");
        using (var c = new SqliteConnection(_db.ConnectionString))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                INSERT INTO usage_events (at, run_key, member, vhost, path, status, model, output_tokens)
                VALUES ($at, 'r-old', 'alpha/ada', 'model.yawble.internal', '/v1', 200, 'gemini-3-pro', 10);
                """;
            cmd.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.AddDays(-1).ToString("O", System.Globalization.CultureInfo.InvariantCulture));
            cmd.ExecuteNonQuery();
        }
        Assert.Equal(["gemini-3-pro"], new SqliteModelsUsed(_db.ConnectionString).Used(AgentCli.Antigravity, ModelCatalog.RunsWithin));
        var pane = new MemberModels(_db.ConnectionString, _profiles, new AgentDefaultsStore(_db.ConnectionString)).For(new MemberRow(1, 1, "alpha", "ada", "member", cli, "", "", "default"));
        Assert.Equal(("gemini-3-pro", MemberModelSources.Observed), (pane.Model, pane.Source));
    }

    // ------------------------------------------------------------------ said, not offered

    [Fact]
    public async Task ReadinessGivesTheNotice_WhateverADetectionSays()
    {
        var choices = await AgentReadiness.ChoicesAsync(new FakeCliDetector(TestClis.Found("antigravity", "agy.exe", [], [])), Ct);
        Assert.Equal(new AgentChoice("antigravity", false, Notice), choices.Single(c => c.Cli == "antigravity"));
        Assert.Equal(new AgentChoice("antigravity", false, Notice), AgentReadiness.Of("antigravity", null));
    }

    [Fact]
    public async Task HealthNamesTheTeamAndWhoUsesIt_WithTheNoticeAndTheFix_AndNothingForGrokUnified()
    {
        await using var bus = Engine();
        await bus.StartAsync(Ct);
        await bus.CreateTeamAsync("Alpha", ct: Ct);
        var ada = await bus.AddMemberAsync("Alpha", "Ada", "antigravity", Ct);
        var bo = await bus.AddMemberAsync("Alpha", "Bo", "My Agy", Ct);
        await bus.AddMemberAsync("Alpha", "Cy", "grok-unified", Ct);
        var doctor = new DoctorService(new QuietSystem(), null, null, null, null, new DoctorHostTeams(bus, _db.ConnectionString));
        async Task<DoctorCheck> Teams() => (await doctor.RunAsync(Ct)).Single(c => c.Id == "teams");

        var check = await Teams();
        Assert.Equal("warn", check.Status);
        Assert.Contains($"Alpha: Ada uses Antigravity. {Notice} Choose another agent.", check.Detail);
        Assert.Contains($"Alpha: Bo uses My Agy, which is based on Antigravity. {Notice} Choose another agent.", check.Detail);
        Assert.DoesNotContain("Cy", check.Detail);

        await bus.UpdateMemberAsync(ada.Id, "claude", "", "", "default", Ct);
        await bus.UpdateMemberAsync(bo.Id, "claude", "", "", "default", Ct);
        Assert.Equal("ok", (await Teams()).Status);
    }

    [Fact]
    public void NoToolTextAndNoListOfNamesOffersIt()
    {
        var tools = ConciergeTools.Definitions(withActions: true).ToJsonString();
        Assert.Contains("team_agent_change", tools);
        Assert.DoesNotContain("antigravity", tools, StringComparison.OrdinalIgnoreCase);
        var unknown = Assert.Throws<ArgumentException>(() => AgentResolvers.Resolve(_profiles, "nobody")).Message;
        Assert.DoesNotContain("antigravity", unknown);
        Assert.DoesNotContain("My Agy", unknown);
    }

    // ------------------------------------------------------------------ what is set to it stays

    [Theory]
    [InlineData("antigravity")]
    [InlineData("My Agy")]
    public async Task ARoleAHireListAndTheTeamDefaults_KeepIt_SaveTheirOtherFields_AndCanLeaveIt(string cli)
    {
        await using var bus = Engine();
        await bus.StartAsync(Ct);
        await bus.SaveRoleAsync(new RoleRow("Painter", "Paints.", cli, null), null, Ct);
        await bus.SaveRoleAsync(new RoleRow("Painter", "Paints screens.", cli, "m-1"), "Painter", Ct);
        Assert.Equal(new RoleRow("Painter", "Paints screens.", cli, "m-1"), (await bus.RolesAsync(Ct)).Single(r => r.Name == "Painter"));

        await bus.SetTeamDefaultsAsync(new ManagerDefault("Boss", cli), [new MemberDefault("Ada", cli, true)], null, null, Ct, [new HireListRow("Painter", cli, null)]);
        await bus.SetTeamDefaultsAsync(new ManagerDefault("Chief", cli), null, null, null, Ct);
        var saved = await bus.TeamDefaultsAsync(Ct);
        Assert.Equal((new ManagerDefault("Chief", cli), cli, cli), (saved.Manager, saved.Members.Single().Cli, saved.HireList.Single().Agent));

        await bus.SaveRoleAsync(new RoleRow("Painter", "Paints screens.", "claude", null), "Painter", Ct);
        await bus.SetTeamDefaultsAsync(new ManagerDefault("Chief", "claude"), [], null, null, Ct, []);
        Assert.Equal("claude", (await bus.RolesAsync(Ct)).Single(r => r.Name == "Painter").Agent);
        Assert.Equal("claude", (await bus.TeamDefaultsAsync(Ct)).Manager.Cli);
    }

    [Fact]
    public void ACustomAgentOnIt_SavesItsNameAndModel_AndKeepsItsBase()
    {
        var mine = _profiles.Get("My Agy")!;
        var saved = _profiles.Update(mine.Id, "Mine", "gemini-3-pro", [], [], []);
        Assert.Equal(("Mine", "gemini-3-pro", AgentCli.Antigravity), (saved.Name, saved.DefaultModel, saved.BaseCli));
    }

    [Theory]
    [InlineData("antigravity")]
    [InlineData("My Agy")]
    public async Task AnImportedTeamsMember_KeepsIt(string cli)
    {
        var file = Path.Combine(_dir, "alpha.zip");
        await using (var source = Engine(Path.Combine(_dir, "source")))
        {
            await source.StartAsync(Ct);
            var id = await source.CreateTeamAsync("Alpha", ct: Ct);
            await source.AddMemberAsync("Alpha", "Ada", cli, Ct);
            await source.ExportTeamAsync(id, file, Ct);
        }
        using var db = new TempDb();
        await using var target = Engine(Path.Combine(_dir, "target"), db);
        var profiles = new AgentProfileStore(db.ConnectionString, new AgentChangeLog(db.ConnectionString));
        NotOfferedAgentTests.OnTheHidden(db, profiles, "My Agy", "antigravity");
        target.AgentResolver = profiles;
        await target.StartAsync(Ct);
        await target.ImportTeamAsync(file, null, Ct, goAheadAnyway: true);
        var ada = (await target.AllMemberRowsAsync(Ct)).Single(m => m.Name == "Ada");
        Assert.Equal(cli, ada.Cli);
        Assert.Equal("claude", (await target.UpdateMemberAsync(ada.Id, "claude", "", "", "default", Ct)).Cli);
    }

    /// <summary>
    /// The screens of a stored member, through the window's own calls, with the policy store as the app wires it (each save
    /// compiles a sample run of the member): none throws, and its policy still saves.
    /// </summary>
    [Theory]
    [InlineData("antigravity")]
    [InlineData("My Agy")]
    public async Task AStoredMembersScreens_ItsPolicyAndItsHistory_StillOpen(string cli)
    {
        await using var bus = Engine();
        var log = new AgentChangeLog(_db.ConnectionString);
        bus.AgentChanges = log;
        await bus.StartAsync(Ct);
        await bus.CreateTeamAsync("Alpha", ct: Ct);
        var ada = await bus.AddMemberAsync("Alpha", "Ada", cli, Ct);
        var terminals = new TerminalHub(new AppEvents());
        var (home, dataDir, install) = OperatingSystem.IsWindows()
            ? (@"C:\Users\pat", @"C:\Users\pat\AppData\Local\Yawble\data", @"C:\Program Files\Yawble")
            : ("/home/pat", "/home/pat/.local/share/yawble/data", "/opt/yawble");
        var layouts = new MemberLayouts(dataDir, install, home, agents: _profiles);
        var ui = new UiRpc(bus, new PolicyStore(_db.ConnectionString, PolicyStore.ThroughSandbox), layouts, new FakeModelCredentials(),
            new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, bus), terminals, 16_384);
        var rpc = new RpcDispatcher(new Yawble.Core.Sandboxing.SandboxPlatformInfo(), () => [], ui: ui);
        using var _ = Actor.Use(Actor.Window);
        async Task<JsonNode> Call(string method, JsonObject? p = null) => (await rpc.DispatchAsync(method, p, Ct))!;

        var everyone = await bus.AllMemberRowsAsync(Ct);
        Assert.Equal(AgentCli.Antigravity, layouts.For(everyone.Single(m => m.Name == "Ada"), everyone).Cli);
        Assert.Equal(cli, (string?)(await Call("members.get", new JsonObject { ["memberId"] = ada.Id }))["cli"]);
        Assert.Equal("Alpha", (string?)(await Call("app.overview"))["teams"]!.AsArray().Single()!["name"]);
        var team = (await bus.TeamsAsync(Ct)).Single().Id;
        var card = (await Call("teams.agents", new JsonObject { ["teamId"] = team })).AsArray().Single(c => (string?)c!["member"]!["name"] == "Ada")!;
        Assert.Equal("model + bus", (string?)card["net"]);
        Assert.Empty(card["policyProblems"]!.AsArray());

        var before = await Call("policy.getMember", new JsonObject { ["memberId"] = ada.Id });
        Assert.Empty(before["violations"]!.AsArray());
        var saved = await Call("policy.saveOverride", new JsonObject { ["memberId"] = ada.Id, ["override"] = new JsonObject { ["compute"] = new JsonObject { ["wallTimeoutSec"] = 900 } } });
        Assert.Equal(900, (int?)saved["override"]!["compute"]!["wallTimeoutSec"]);

        await bus.UpdateMemberAsync(ada.Id, "claude", "", "", "default", Ct);
        Assert.Contains(log.HistoryOfMember("Alpha", "Ada"), c => c.ToString().Contains(cli, StringComparison.Ordinal));
        Assert.NotEmpty(log.HistoryOfAgent(cli));
    }

    /// <summary>The mode its policy is checked with carries nothing: no argument of its own, file, variable, sign-in or model host.</summary>
    [Fact]
    public void ItsMode_CarriesNothingOfItsOwn()
    {
        const CredentialMode mode = CredentialMode.AntigravityHostSignIn;
        Assert.Equal(mode, AgentPresets.HostSignInMode(AgentCli.Antigravity));
        Assert.Equal(AgentCli.Antigravity, AgentPresets.CliOf(mode));
        Assert.False(AgentPresets.IsHostSignIn(mode));
        foreach (var os in Enum.GetValues<TargetOs>())
        {
            var run = PolicyFixtures.Run(os, mode);
            Assert.Equal(run.Layout.CliCommand, AgentPresets.Arguments(run.Layout, mode, RunKind.Interactive, null, "s-1", null));
            Assert.Empty(AgentPresets.Seeds(run.Layout, mode));
            var compiled = SandboxRequestCompiler.Compile(PolicyFixtures.Global, null, null, run);
            Assert.Empty(SandboxRequestInvariants.Check(compiled, run));
            Assert.DoesNotContain(compiled.Gateway.AllowHosts, h => h.Contains("google", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public async Task AComputerPolicyThatNamesIt_LoadsAsItIs()
    {
        var store = new ComputerPolicyStore(_dir, () => "inst_Aa1Bb2Cc3");
        store.Save(new AppliedComputerPolicy
        {
            InstanceId = "inst_Aa1Bb2Cc3", Org = "org_1", OrgName = "Acme", Version = 1,
            Settings = JsonNode.Parse("""{"agents.allowed":{"antigravity":["*"],"claude":["*"]},"agents.default":{"agent":"antigravity","model":"gemini-3-pro"}}""")!.AsObject(),
            Issued = "2026-12-08T12:00:00.0000000Z", Applied = DateTimeOffset.UtcNow, BundleId = "bnd_1",
        });
        var view = new PolicyView(store);
        Assert.True(view.IsAgentAllowed(AgentCli.Antigravity));
        Assert.True(view.IsAgentAllowed(AgentCli.Claude));
        Assert.False(view.IsAgentAllowed(AgentCli.Codex));
        Assert.Equal(new PolicyDefault("antigravity", "gemini-3-pro"), view.Default());

        await using var bus = Engine();
        await bus.StartAsync(Ct);
        bus.PolicyDefaultAgent = () => view.Default()?.Agent;
        Assert.Equal("antigravity", (await bus.TeamDefaultsAsync(Ct)).Manager.Cli);
        await bus.SetTeamDefaultsAsync(new ManagerDefault("Boss", "claude"), null, null, null, Ct);
        Assert.Equal("claude", (await bus.TeamDefaultsAsync(Ct)).Manager.Cli);
    }
}
