using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Gateway;
using Yawble.Core.Ipc;
using Yawble.Core.Launch;
using Yawble.Core.Link;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Skills;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Launch;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The team setting "Allow new hiring" (teams.allowHiring, 0101): on by default, read and set over the real UiRpc
/// dispatcher; when off, the Manager's hire is refused once the team has a member besides the Manager, hiring shows the
/// existing members, and a person's own add is unaffected. Fakes only.
/// </summary>
public class TeamAllowHiringTests
{
    private const string Off = "The person turned off new hiring for this team: give the card to one of your existing members";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Rig : IAsyncDisposable
    {
        public TempDb Db { get; } = new();
        public BusEngine Bus { get; private set; } = null!;
        public RpcDispatcher Rpc { get; private set; } = null!;
        public List<string> Lines { get; } = [];
        public long TeamId { get; private set; }

        public static async Task<Rig> StartAsync(ScriptedRunner runner)
        {
            var rig = new Rig();
            rig.Bus = new BusEngine(rig.Db.OpenStore(), runner, new BusOptions
            {
                SafetyPoll = TimeSpan.FromMilliseconds(100),
                IdleOffer = false,
                Log = l => { lock (rig.Lines) rig.Lines.Add(l); },
                AvailableAgents = _ => Task.FromResult<IReadOnlyList<AgentChoice>>(
                    [new AgentChoice("claude", true, "installed and signed in"), new AgentChoice("codex", true, "installed and signed in")]),
            }) { NameRandom = new Random(7) };
            await rig.Bus.StartAsync(Ct);
            var terminals = new TerminalHub(new AppEvents());
            var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
            var dataDir = OperatingSystem.IsWindows() ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data";
            var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
            var ui = new UiRpc(rig.Bus, new PolicyStore(rig.Db.ConnectionString), new MemberLayouts(dataDir, install, home), new FakeModelCredentials(),
                new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, rig.Bus), terminals, 16_384);
            rig.Rpc = new RpcDispatcher(new SandboxPlatformInfo(), () => [], ui: ui);
            await rig.Call("teams.setDefaults", new { memberNamesText = "Priya\nTomas\nWren\nAmara\nZed" });
            rig.TeamId = (await rig.Call("teams.create", new { noRepo = true, name = "Alpha", managerCli = "claude", members = Array.Empty<object>(),
                hireList = new object[] { new { role = "Developer", agent = "codex", model = "gpt-5" } } }))!["teamId"]!.GetValue<long>();
            return rig;
        }

        public async Task<JsonNode?> Call(string method, object? args = null) =>
            await WireId.WithTeamNumberAsync(Bus, method, Rpc.DispatchAsync(method, args is null ? null : JsonSerializer.SerializeToNode(args)!.AsObject(), Ct));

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

    /// <summary>Starts the rig and runs the team's Manager once with <paramref name="script"/>, waited for.</summary>
    private static async Task<Rig> ManagerRunAsync(Func<Rig, RunContext, Task> script, Func<Rig, Task>? setUp = null)
    {
        var done = new TaskCompletionSource();
        var runner = new ScriptedRunner();
        Rig? rig = null;
        runner.On("Alpha/Manager", async (run, _) =>
        {
            try { await script(rig!, run); done.TrySetResult(); }
            catch (Exception e) { done.TrySetException(e); }
            return RunResult.Ok;
        });
        rig = await Rig.StartAsync(runner);
        if (setUp is not null) await setUp(rig);
        await rig.Bus.PersonTellAsync("Alpha", "Manager", "build it", ct: Ct);
        await done.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        return rig;
    }

    private static async Task<bool> On(Rig rig) => (await rig.Call("teams.allowHiring", new { teamId = rig.TeamId }))!["on"]!.GetValue<bool>();

    private static async Task<List<string>> NonManagers(Rig rig) =>
        (await rig.Bus.AllMemberRowsAsync(Ct)).Where(m => m.Team == "Alpha" && m.Role != "manager").Select(m => m.Name).ToList();

    [Fact]
    public async Task OnByDefault_ReadAndSetOverTheRpc_OmittedOnReads_AndABadOnIsRefused()
    {
        await using var rig = await Rig.StartAsync(new ScriptedRunner());
        Assert.True(await On(rig));
        Assert.Equal("""{"on":false}""", (await rig.Call("teams.allowHiring", new { teamId = rig.TeamId, on = false }))!.ToJsonString());
        Assert.False(await On(rig));
        Assert.Equal("""{"on":true}""", (await rig.Call("teams.allowHiring", new { teamId = rig.TeamId, on = true }))!.ToJsonString());
        Assert.True(await On(rig));
        foreach (var bad in new object[] { "false", 0, 1, new[] { false } })
        {
            var e = await Assert.ThrowsAsync<RpcException>(() => rig.Call("teams.allowHiring", new { teamId = rig.TeamId, on = bad }));
            Assert.Equal("bad_request", e.Code);
        }
        Assert.True(await On(rig));
    }

    [Fact]
    public async Task OffWithMembers_RefusesTheHireBeforeAnyMemberIsMade_AndTheActivityNamesIt_OnAllowsItAgain()
    {
        var seen = new Dictionary<string, (string Text, bool Error)>();
        List<string> before = [], afterRefusal = [];
        await using var rig = await ManagerRunAsync(async (r, run) =>
        {
            seen["first"] = await Tool(run, "hire", new { role = "Developer" });
            await r.Call("teams.allowHiring", new { teamId = r.TeamId, on = false });
            before = await NonManagers(r);
            seen["hiring"] = await Tool(run, "hiring", new { });
            seen["refused"] = await Tool(run, "hire", new { role = "Developer" });
            afterRefusal = await NonManagers(r);
            await r.Call("teams.allowHiring", new { teamId = r.TeamId, on = true });
            seen["again"] = await Tool(run, "hire", new { role = "Developer" });
        });

        Assert.False(seen["first"].Error, seen["first"].Text);
        Assert.Single(before);
        Assert.True(seen["refused"].Error);
        Assert.Contains("hiring_off", seen["refused"].Text);
        Assert.Contains(Off, seen["refused"].Text);
        Assert.Equal(before, afterRefusal);

        var hiring = JsonNode.Parse(seen["hiring"].Text)!.AsObject();
        Assert.Equal("off", hiring["hiring"]!.GetValue<string>());
        Assert.Equal(Off, hiring["message"]!.GetValue<string>());
        var member = Assert.Single(hiring["members"]!.AsArray())!.AsObject();
        Assert.Equal(before[0], member["name"]!.GetValue<string>());
        Assert.Equal(("Developer", "codex", "gpt-5", "idle"),
            (member["role"]!.GetValue<string>(), member["agent"]!.GetValue<string>(), member["model"]!.GetValue<string>(), member["state"]!.GetValue<string>()));

        Assert.False(seen["again"].Error, seen["again"].Text);
        Assert.Equal(2, (await NonManagers(rig)).Count);
        lock (rig.Lines)
        {
            Assert.Contains(rig.Lines, l => l.Contains("Allow new hiring turned off"));
            Assert.Contains(rig.Lines, l => l.Contains("Allow new hiring turned on"));
            Assert.Contains(rig.Lines, l => l.Contains("hire refused: " + Off));
            Assert.Contains(rig.Lines, l => l.Contains("hired Alpha/") || l.Contains(" hired "));
        }
    }

    [Fact]
    public async Task OffWithNoMemberBesidesTheManager_StillAllowsTheFirstHire()
    {
        (string Text, bool Error) hired = default;
        await using var rig = await ManagerRunAsync(async (r, run) => hired = await Tool(run, "hire", new { role = "Developer" }),
            async r => await r.Call("teams.allowHiring", new { teamId = r.TeamId, on = false }));
        Assert.False(hired.Error, hired.Text);
        Assert.Single(await NonManagers(rig));
        Assert.False(await On(rig));
    }

    [Fact]
    public async Task APersonsOwnAdd_IsUnaffectedWhileOff()
    {
        await using var rig = await Rig.StartAsync(new ScriptedRunner());
        await rig.Bus.AddMemberAsync("Alpha", "Ada", ct: Ct);
        await rig.Call("teams.allowHiring", new { teamId = rig.TeamId, on = false });
        await rig.Bus.AddMemberAsync("Alpha", "Bo", ct: Ct);
        Assert.Equal(["Ada", "Bo"], (await NonManagers(rig)).Order().ToList());
    }

    [Fact]
    public void AVisitorMayReadIt_ButNotSetIt_AFullViewerMay()
    {
        Assert.True(RemoteAccess.OnAllowList("teams.allowHiring"));
        Assert.Null(RemoteAccess.Refusal("teams.allowHiring", new JsonObject { ["teamId"] = 1 }, RemoteAccess.Read));
        foreach (var on in new[] { true, false })
        {
            var set = new JsonObject { ["teamId"] = 1, ["on"] = on };
            Assert.Equal(RemoteAccess.ReadOnlyRefusal, RemoteAccess.Refusal("teams.allowHiring", set, RemoteAccess.Read));
            Assert.Null(RemoteAccess.Refusal("teams.allowHiring", set, RemoteAccess.Full));
        }
    }

    [Fact]
    public void TheHiringSkill_TellsTheManagerWhatOffMeans()
    {
        var body = SkillCatalog.BuiltIns.Single(s => s.Name == "hiring").Body;
        var text = string.Join(' ', body.Split((char[])['\n', ' '], StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("turn off new hiring", text);
        Assert.Contains("hiring: off", text);
        Assert.Contains("give the card to one of them", text);
    }
}
