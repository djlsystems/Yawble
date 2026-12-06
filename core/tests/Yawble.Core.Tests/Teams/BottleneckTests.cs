using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Gateway;
using Yawble.Core.Ipc;
using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Launch;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The bottleneck line (Teams.Bottleneck) on fake member rows, and where it is shown: the status tool, the Team page's
/// teams.bottleneck and the Manager's wake prompt. Fake runners only.
/// </summary>
public class BottleneckTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static MemberStatus M(string name, string state = "idle", int queued = 0, string role = "member") =>
        new(name, role, state, null, queued, null);

    private static MemberStatus Manager() => M("Manager", "running", 0, "manager");

    // ---------------------------------------------------------------- the rule

    [Fact]
    public void ATesterHoldingTwoOrMore_WithAnIdleDeveloper_IsTheLine()
    {
        Assert.Equal("TesterYuki has 2 cards queued; 1 developer idle: hire a tester?",
            Bottleneck.Line([Manager(), M("TesterYuki", "running", 2), M("DeveloperAda"), M("DeveloperBo", "running")]));
        Assert.Equal("TesterYuki has 3 cards queued; 2 developers idle: hire a tester?",
            Bottleneck.Line([Manager(), M("TesterYuki", "running", 3), M("DeveloperAda"), M("DeveloperBo")]));
        // Queued and not running (held, waiting for a run) counts the same.
        Assert.Equal("TesterYuki has 2 cards queued; 1 developer idle: hire a tester?",
            Bottleneck.Line([M("TesterYuki", "waits-for-run", 2), M("DeveloperAda")]));
    }

    [Fact]
    public void AReviewer_IsAskedForAReviewer()
    {
        Assert.Equal("ReviewerKim has 4 cards queued; 3 developers idle: hire a reviewer?",
            Bottleneck.Line([Manager(), M("ReviewerKim", "running", 4), M("DeveloperAda"), M("DeveloperBo"), M("DeveloperCy")]));
    }

    [Fact]
    public void NoLine_WithOneQueued_NoIdleDeveloper_NoTester_OrAnotherTesterIdle()
    {
        Assert.Null(Bottleneck.Line([Manager(), M("TesterYuki", "running", 1), M("DeveloperAda")]));
        // Every developer busy: running, or idle but with work waiting.
        Assert.Null(Bottleneck.Line([Manager(), M("TesterYuki", "running", 3), M("DeveloperAda", "running"), M("DeveloperBo", "idle", 1), M("DeveloperCy", "queued", 1)]));
        // No tester or reviewer at all, however much a developer holds.
        Assert.Null(Bottleneck.Line([Manager(), M("DeveloperAda", "running", 5), M("DeveloperBo"), M("WriterZed", "running", 4)]));
        // Two testers sharing the queue, one idle: no line.
        Assert.Null(Bottleneck.Line([Manager(), M("TesterYuki", "running", 3), M("TesterRobert"), M("DeveloperAda")]));
        // A reviewer idle beside the busy tester: still a closing member free.
        Assert.Null(Bottleneck.Line([Manager(), M("TesterYuki", "running", 3), M("ReviewerKim"), M("DeveloperAda")]));
        // The Manager is never a developer, a tester or idle help; an empty team has no line.
        Assert.Null(Bottleneck.Line([M("TesterYuki", "running", 3), M("Manager", "idle", 0, "manager")]));
        Assert.Null(Bottleneck.Line(Array.Empty<MemberStatus>()));
    }

    [Fact]
    public void BothTestersBusy_TheOneWithTheMostIsNamed_TiesByName()
    {
        Assert.Equal("TesterYuki has 4 cards queued; 1 developer idle: hire a tester?",
            Bottleneck.Line([M("TesterRobert", "running", 2), M("TesterYuki", "running", 4), M("DeveloperAda")]));
        Assert.Equal("TesterRobert has 2 cards queued; 1 developer idle: hire a tester?",
            Bottleneck.Line([M("TesterYuki", "running", 2), M("TesterRobert", "running", 2), M("DeveloperAda")]));
        // The busy one with 1 queued is not idle: the other's line stands.
        Assert.Equal("TesterYuki has 2 cards queued; 1 developer idle: hire a tester?",
            Bottleneck.Line([M("TesterRobert", "running", 1), M("TesterYuki", "running", 2), M("DeveloperAda")]));
    }

    [Theory]
    [InlineData("TesterYuki", "Tester")]
    [InlineData("Tester", "Tester")]
    [InlineData("ReviewerKim", "Reviewer")]
    [InlineData("DeveloperAda", "Developer")]
    [InlineData("Testers", null)]
    [InlineData("TestingBot", null)]
    [InlineData("testerwren", null)]
    [InlineData("Ada", null)]
    [InlineData("SeniorDeveloperAda", null)]
    public void TheJobWord_IsTheIdsFirstWord(string name, string? word) => Assert.Equal(word, Bottleneck.JobWord(name));

    // ---------------------------------------------------------------- where it is shown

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

    private static RpcDispatcher Ui(TempDb db, BusEngine bus)
    {
        var terminals = new TerminalHub(new AppEvents());
        var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
        var dataDir = OperatingSystem.IsWindows() ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data";
        var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
        var ui = new UiRpc(bus, new PolicyStore(db.ConnectionString), new MemberLayouts(dataDir, install, home), new FakeModelCredentials(),
            new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, bus), terminals, 16_384);
        return new RpcDispatcher(new SandboxPlatformInfo(), () => [], ui: ui);
    }

    /// <summary>What the Manager's run saw: its prompt and the status tool's text.</summary>
    private sealed record ManagerSaw(string Prompt, string Status);

    /// <summary>
    /// Team Alpha: Manager, TesterYuki (held busy on its first instruction while <paramref name="queued"/> more wait for it),
    /// DeveloperAda (idle: never told), and <paramref name="extra"/> members. The Manager is told once; returns what its run saw
    /// and the Team page's teams.bottleneck answer then.
    /// </summary>
    private static async Task<(ManagerSaw Saw, JsonNode? Page)> RunAsync(int queued, params string[] extra)
    {
        using var db = new TempDb();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var saw = new TaskCompletionSource<ManagerSaw>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new ScriptedRunner();
        runner.On("Alpha/TesterYuki", async (run, ct) =>
        {
            await release.Task.WaitAsync(ct);
            return RunResult.Ok;
        });
        runner.On("Alpha/Manager", async (run, ct) =>
        {
            try { saw.TrySetResult(new ManagerSaw(TeamPrompt.For(run), (await Tool(run, "status", new { })).Text)); }
            catch (Exception e) { saw.TrySetException(e); }
            return RunResult.Ok;
        });
        await using var engine = new BusEngine(db.OpenStore(), runner, new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false });
        await engine.CreateTeamAsync("Alpha", ct: Ct);
        await engine.AddMemberAsync("Alpha", "TesterYuki", ct: Ct);
        await engine.AddMemberAsync("Alpha", "DeveloperAda", ct: Ct);
        foreach (var name in extra) await engine.AddMemberAsync("Alpha", name, ct: Ct);
        await engine.StartAsync(Ct);
        var teamId = (await engine.TeamsAsync(Ct)).Single(t => t.Name == "Alpha").Id;
        var rpc = Ui(db, engine);

        var root = await engine.PersonTellAsync("Alpha", "TesterYuki", "verify card 1", ct: Ct);
        await Wait.UntilAsync(() => runner.AdmittedNames().Contains("Alpha/TesterYuki"), "TesterYuki running");
        for (var i = 0; i < queued; i++) await engine.PersonTellAsync("Alpha", "TesterYuki", $"verify card {i + 2}", root.Seq, Ct);
        var page = await rpc.DispatchAsync("teams.bottleneck", new JsonObject { ["teamId"] = teamId }, Ct);
        await engine.PersonTellAsync("Alpha", "Manager", "how is it going?", ct: Ct);
        var seen = await saw.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        release.SetResult();
        await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiescent", TimeSpan.FromSeconds(30));
        return (seen, page);
    }

    [Fact]
    public async Task ATesterHoldingTwo_IsInTheStatusTool_TheTeamPage_AndTheManagersPrompt()
    {
        const string line = "TesterYuki has 2 cards queued; 1 developer idle: hire a tester?";
        var (saw, page) = await RunAsync(queued: 2);

        // The status tool: the roster, then the top-level bottleneck, then the team's host runs, then the run-slot line (which
        // stays last).
        var lines = saw.Status.Split(Environment.NewLine);
        Assert.Equal(4, lines.Length);
        Assert.Equal(line, JsonNode.Parse(lines[1])!["bottleneck"]!.GetValue<string>());
        Assert.Equal("Host runs of your team: none.", lines[2]);
        Assert.StartsWith("Run slots:", lines[3]);
        // The Team page's banner, and the Manager's wake prompt: the same line, once.
        Assert.Equal(line, page!["bottleneck"]!.GetValue<string>());
        Assert.Equal(1, CountOf(saw.Prompt, line));
        Assert.True(saw.Prompt.IndexOf(line, StringComparison.Ordinal) < saw.Prompt.IndexOf("Your instruction:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OneQueued_OrAnotherTesterIdle_NoLineAnywhere()
    {
        foreach (var (queued, extra) in new[] { (1, Array.Empty<string>()), (2, new[] { "TesterRobert" }) })
        {
            var (saw, page) = await RunAsync(queued, extra);
            var lines = saw.Status.Split(Environment.NewLine);
            Assert.Equal("""{"bottleneck":null}""", lines[1]);
            Assert.Null(page!["bottleneck"]);
            Assert.DoesNotContain("cards queued", saw.Prompt);
            Assert.DoesNotContain("hire a tester", saw.Prompt);
        }
    }

    [Fact]
    public async Task AMembersPrompt_NeverCarriesTheLine()
    {
        using var db = new TempDb();
        var prompts = new List<string>();
        var runner = new ScriptedRunner();
        runner.On("Alpha/DeveloperAda", (run, _) =>
        {
            lock (prompts) prompts.Add(TeamPrompt.For(run));
            return Task.FromResult(RunResult.Ok);
        });
        await using var engine = new BusEngine(db.OpenStore(), runner, new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false });
        await engine.CreateTeamAsync("Alpha", ct: Ct);
        await engine.AddMemberAsync("Alpha", "DeveloperAda", ct: Ct);
        await engine.StartAsync(Ct);
        await engine.PersonTellAsync("Alpha", "DeveloperAda", "build it", ct: Ct);
        await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiescent", TimeSpan.FromSeconds(30));
        Assert.DoesNotContain("hire a", Assert.Single(prompts));
    }

    private static int CountOf(string text, string needle)
    {
        var n = 0;
        for (var at = text.IndexOf(needle, StringComparison.Ordinal); at >= 0; at = text.IndexOf(needle, at + needle.Length, StringComparison.Ordinal)) n++;
        return n;
    }
}
