using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Policy;
using Yawble.Core.Provenance;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// What a call may name by uid and identifier: the team in teamId, a card in cardId, a script, host task or bus run in
/// runId; the audit row keeps the team's name when the team was named by its uid (a delete too); teams.create answers the
/// new team's uid; an integrations call whose teamId names no team is refused, never read as every team. Fakes only.
/// </summary>
public class UidInboundTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Rig : IAsyncDisposable
    {
        public TempDb Db { get; } = new();
        public BusEngine Engine { get; private set; } = null!;
        public UiRpc Ui { get; private set; } = null!;
        public AuditLog Audit { get; private set; } = null!;
        public RpcDispatcher Rpc { get; private set; } = null!;
        public string Uid { get; private set; } = "";

        public static async Task<Rig> CreateAsync()
        {
            var rig = new Rig();
            rig.Engine = new BusEngine(rig.Db.OpenStore(), new ScriptedRunner(), new BusOptions { IdleOffer = false });
            await rig.Engine.CreateTeamAsync("Alpha", ct: Ct);
            var terminals = new TerminalHub(new AppEvents());
            var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
            var dataDir = OperatingSystem.IsWindows() ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data";
            var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
            rig.Ui = new UiRpc(rig.Engine, new PolicyStore(rig.Db.ConnectionString), new MemberLayouts(dataDir, install, home), new FakeModelCredentials(),
                new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, rig.Engine), terminals, 16_384);
            rig.Audit = new AuditLog(rig.Db.ConnectionString);
            var integrations = new Yawble.Core.Integrations.IntegrationService(rig.Db.ConnectionString, rig.Engine);
            rig.Rpc = new RpcDispatcher(new Yawble.Core.Sandboxing.SandboxPlatformInfo(), () => [], ui: rig.Ui, audit: rig.Audit, integrations: integrations);
            rig.Uid = (await rig.Engine.TeamKeysForScreenAsync(Ct)).Single().Uid;
            return rig;
        }

        public Task<JsonNode?> Call(string method, JsonObject? p) => Rpc.DispatchAsAsync(Actor.Window, method, p, Ct);

        public ValueTask DisposeAsync()
        {
            Db.Dispose();
            return Engine.DisposeAsync();
        }
    }

    private sealed class Launcher : Yawble.Core.Scripts.IScriptLauncher
    {
        public Task<Yawble.Core.Launch.LaunchOutcome> RunAsync(Yawble.Core.Launch.LaunchRequest request, CancellationToken ct) => throw new InvalidOperationException("no run is started here");

        public bool Stop(string runKey) => false;
    }

    [Fact]
    public async Task RunIdAndCardId_AcceptTheirIdentifiers_AndLeaveWhatIsNotTheirKindAlone()
    {
        await using var rig = await Rig.CreateAsync();
        var p = new JsonObject { ["runId"] = "ENG-S7", ["cardId"] = "ENG-3" };
        await rig.Ui.ResolveNamesAsync(p, Ct);
        Assert.Equal((7L, 3L), (p["runId"]!.GetValue<long>(), p["cardId"]!.GetValue<long>()));

        foreach (var (text, number) in new[] { ("ENG-T9", 9L), ("eng-r12", 12L), ("run 5", 5L), ("41", 41L) })
        {
            var q = new JsonObject { ["runId"] = text };
            await rig.Ui.ResolveNamesAsync(q, Ct);
            Assert.Equal(number, q["runId"]!.GetValue<long>());
        }

        // A deliverable's or a card's identifier is no run, and a run's is no card: left for the route to refuse.
        var wrong = new JsonObject { ["runId"] = "ENG-D5", ["cardId"] = "ENG-S7" };
        await rig.Ui.ResolveNamesAsync(wrong, Ct);
        Assert.Equal(("ENG-D5", "ENG-S7"), (wrong["runId"]!.GetValue<string>(), wrong["cardId"]!.GetValue<string>()));

        var plain = new JsonObject { ["runId"] = 12, ["cardId"] = 4 };
        await rig.Ui.ResolveNamesAsync(plain, Ct);
        Assert.Equal((12L, 4L), (plain["runId"]!.GetValue<long>(), plain["cardId"]!.GetValue<long>()));
    }

    [Fact]
    public async Task ARunNamedByIdentifier_IsFoundByTheScriptsMethods()
    {
        await using var rig = await Rig.CreateAsync();
        var store = new Yawble.Core.Scripts.ScriptStore(rig.Db.ConnectionString);
        var folders = new Yawble.Core.Scripts.ScriptFolders(Path.Combine(rig.Db.Dir, "scripts"), new Yawble.Core.Teams.HostGit(Path.Combine(rig.Db.Dir, "gitconfig-empty")));
        var runner = new Yawble.Core.Scripts.ScriptRunner(store, folders, new Launcher(), new Yawble.Core.Tests.Scripts.FakeNode("/usr/bin/node", new Version(22, 0)), () => 4, Path.Combine(rig.Db.Dir, "exports"));
        try
        {
            rig.Ui.Scripts = new ScriptsRpc(rig.Engine, store, folders, runner, null, (team, name) => false);
            await Verify(rig);
        }
        finally
        {
            await runner.StopAsync();
        }
    }

    private static async Task Verify(Rig rig)
    {
        var refused = await Assert.ThrowsAsync<RpcException>(() => rig.Call("scripts.runGet", new JsonObject { ["runId"] = "ENG-S7" }));
        // Resolved to run 7, which there is none of: the refusal is the route's not_found, not "runId is needed" or a type error.
        Assert.Equal("not_found", refused.Code);
    }

    [Fact]
    public async Task TheAuditRow_KeepsTheTeamsName_WhenTheCallNamedTheTeamByItsUid_AndWhenItDeletedIt()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.Call("teams.allowHiring", new JsonObject { ["teamId"] = rig.Uid, ["on"] = false });
        var row = rig.Audit.Recent().Single(r => r.Method == "teams.allowHiring");
        Assert.Contains("team=Alpha", row.Target);

        await rig.Call("teams.delete", new JsonObject { ["teamId"] = rig.Uid, ["confirm"] = "Alpha" });
        var deleted = rig.Audit.Recent().Single(r => r.Method == "teams.delete");
        Assert.Equal("done", deleted.Outcome);
        Assert.Contains("team=Alpha", deleted.Target);
    }

    [Fact]
    public async Task TeamsCreate_AnswersTheNewTeamsUid()
    {
        await using var rig = await Rig.CreateAsync();
        var answer = (await rig.Call("teams.create", new JsonObject { ["noRepo"] = true, ["name"] = "Beta", ["managerCli"] = "claude", ["members"] = new JsonArray() }))!.AsObject();
        Assert.True(answer["teamId"]!.AsValue().TryGetValue<string>(out var uid), "teamId is the uid, as text");
        var made = (await rig.Engine.TeamKeysForScreenAsync(Ct)).Single(k => k.Name == "Beta");
        Assert.Equal(made.Uid, uid);
    }

    [Theory]
    [InlineData("nobody")]
    [InlineData("ENG-1")]
    [InlineData(1.5)]
    public async Task AnIntegrationsCall_WhoseTeamIdNamesNoTeam_IsRefused_NeverReadAsEveryTeam(object teamId)
    {
        await using var rig = await Rig.CreateAsync();
        var p = new JsonObject
        {
            ["name"] = "gh", ["choices"] = new JsonArray(),
            ["teamId"] = teamId is string s ? JsonValue.Create(s) : JsonValue.Create((double)teamId),
        };
        var refused = await Assert.ThrowsAsync<RpcException>(() => rig.Call("integrations.saveChecklist", p));
        Assert.Equal("invalid_params", refused.Code);
        var read = await Assert.ThrowsAsync<RpcException>(() => rig.Call("integrations.checklist", new JsonObject { ["name"] = "gh", ["teamId"] = p["teamId"]!.DeepClone() }));
        Assert.Equal("invalid_params", read.Code);
    }

    [Fact]
    public async Task AnIntegrationsCall_WithNoTeamId_OrNull_StillMeansEveryTeam()
    {
        await using var rig = await Rig.CreateAsync();
        foreach (var teamId in new JsonNode?[] { null, JsonValue.Create<string?>(null) })
        {
            var p = new JsonObject { ["name"] = "gh", ["choices"] = new JsonArray(), ["teamId"] = teamId };
            var e = await Record.ExceptionAsync(() => rig.Call("integrations.saveChecklist", p));
            // Whatever else the call says (there is no gh here), it is not the teamId that is refused.
            Assert.False(e is RpcException { Code: "invalid_params" } r && r.Message.Contains("teamId", StringComparison.Ordinal), e?.Message);
        }
    }
}
