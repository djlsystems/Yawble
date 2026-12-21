using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Policy;
using MemberRef = Yawble.Core.Policy.MemberRef;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Policy;

/// <summary>
/// A start_failed run whose reason says the effective policy is refused marks that member until a successful
/// override, loosen, or folder save. Any other ending does not. While the mark is set a tell is refused and
/// no card starts. The last run stays the run it was.
/// </summary>
public class PolicyRefusedStartTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Reason = "the effective policy is refused: network is closed";

    private static Message Failed(string reason, string failureClass) =>
        new(1, MessageTypes.Failed, JsonSerializer.Serialize(new { reason, failureClass, handedBack = false }),
            "Alpha/Ada", 1, null, 1, DateTimeOffset.UnixEpoch);

    [Fact]
    public void TheWakeNamesTheRefusal_AndLeavesEveryOtherEndingAlone()
    {
        var wake = BatchText.TextOf(Failed(Reason, FailureClasses.StartFailed));
        Assert.Equal(
            $"Ada cannot start: {Reason}. Open that member's settings on the Guardrails tab. Do not give Ada a new card until the policy changes.",
            wake);
        Assert.DoesNotContain("run failed", wake);

        Assert.Contains("run failed", BatchText.TextOf(Failed("not signed in", FailureClasses.StartFailed)));
        Assert.Contains("run failed", BatchText.TextOf(Failed(Reason, FailureClasses.Failed)));
        Assert.Contains("run failed", BatchText.TextOf(Failed(Reason, FailureClasses.Timeout)));
        Assert.Contains("run failed", BatchText.TextOf(Failed(Reason, FailureClasses.Stopped)));
        Assert.Contains("run failed", BatchText.TextOf(Failed("The effective policy is refused: closed", FailureClasses.StartFailed)));

        // A row with no run.retryAfter: the wake says the member waits for the reset, without a time.
        var rate = Yawble.Core.Launch.TranscriptRateLimit.Reason;
        Assert.Equal(
            $"Ada's run is rate limited: {rate}. The member waits until the limit resets; do not tell the member to resume before then.",
            BatchText.TextOf(Failed(rate, FailureClasses.Rate)));
    }

    [Fact]
    public void ASuccessfulOverrideLoosenOrFolderSaveClearsTheMark_ARefusedSaveDoesNot()
    {
        using var db = new TempDb();
        var store = new PolicyStore(db.ConnectionString);
        store.SaveGlobal(PolicyFixtures.Global, PolicyFixtures.Layout(TargetOs.Linux, AgentCli.Claude));
        var team = Insert(db, "INSERT INTO teams (name, created_at) VALUES ('alpha', '2026-11-20T00:00:00Z') RETURNING id;");
        var dev1 = Member(db, team, "dev1");
        var dev2 = Member(db, team, "dev2");
        var linux = PolicyFixtures.Layout(TargetOs.Linux, AgentCli.Claude, new MemberRef("alpha", "dev1"));
        var windows = new Dictionary<long, string> { [dev1] = "dev1", [dev2] = "dev2" };

        store.MarkPolicyRefusedStart(dev1, Reason);
        store.MarkPolicyRefusedStart(dev2, Reason);
        store.SaveGlobal(PolicyFixtures.Global, linux);
        Assert.Equal(Reason, store.PolicyRefusedStart(dev1));
        Assert.Equal(Reason, store.PolicyRefusedStart(dev2));

        Assert.Throws<PolicyException>(() => store.SaveOverride(dev1,
            PolicyPatch.Parse("""{"network":{"allowHosts":["evil.example.com"]}}""", PatchKind.Override), linux));
        Assert.Equal(Reason, store.PolicyRefusedStart(dev1));

        store.SaveOverride(dev1, PolicyFixtures.Override, linux);
        Assert.Null(store.PolicyRefusedStart(dev1));
        Assert.Equal(Reason, store.PolicyRefusedStart(dev2));

        store.MarkPolicyRefusedStart(dev1, Reason);
        Assert.Throws<PolicyException>(() => store.SaveLoosen(dev1, PolicyFixtures.Loosen, linux, ["not the list"]));
        Assert.Equal(Reason, store.PolicyRefusedStart(dev1));
        store.SaveLoosen(dev1, PolicyFixtures.Loosen, linux, store.PreviewLoosen(dev1, PolicyFixtures.Loosen, linux));
        Assert.Null(store.PolicyRefusedStart(dev1));
        Assert.Equal(Reason, store.PolicyRefusedStart(dev2));

        store.MarkPolicyRefusedStart(dev1, Reason);
        var members = store.TeamMemberIds(team).Select(id => (id, PolicyFixtures.Layout(TargetOs.Windows, AgentCli.Claude, new MemberRef("alpha", windows[id])))).ToList();
        Assert.Throws<PolicyException>(() => store.AddTeamFolder(team, "relative", "read", members, [], "alice", "app"));
        Assert.Equal(Reason, store.PolicyRefusedStart(dev1));
        Assert.Equal(Reason, store.PolicyRefusedStart(dev2));

        Assert.Equal(@"Z:\smokesessions", store.AddTeamFolder(team, @"Z:\smokesessions", "read", members, [@"D:\repos\other"], "alice", "app"));
        Assert.Null(store.PolicyRefusedStart(dev1));
        Assert.Null(store.PolicyRefusedStart(dev2));

        store.MarkPolicyRefusedStart(dev1, Reason);
        store.MarkPolicyRefusedStart(dev2, Reason);
        Assert.Null(store.AddTeamFolder(team, @"Z:\smokesessions", "read", members, [@"D:\repos\other"], "alice", "app"));
        Assert.Equal(Reason, store.PolicyRefusedStart(dev1));
        Assert.Equal(Reason, store.PolicyRefusedStart(dev2));
    }

    [Fact]
    public async Task ARefusedStartMarksTheMember_ATellStartsNothing_AndASaveLetsTheNextOneMarkAgain()
    {
        const string rate = "rate limited; next run no sooner than 2026-12-14 01:02:03 UTC";
        using var db = new TempDb();
        var policies = new PolicyStore(db.ConnectionString);
        var askManager = false;
        string? managerRefusal = null;
        var runner = new ScriptedRunner()
            .On("Alpha/Manager", async (run, ct) =>
            {
                if (!askManager) return RunResult.Ok;
                var ex = await Assert.ThrowsAsync<BusRefusal>(() => run.TellAsync("Ada", "a new card", ct));
                managerRefusal = ex.Message;
                Assert.Equal("policy_refused", ex.Code);
                return RunResult.Ok;
            });
        foreach (var (name, result) in new (string, RunResult)[]
        {
            ("Ada", new RunResult(false, Reason, FailureClasses.StartFailed)),
            ("Ben", new RunResult(false, "not signed in", FailureClasses.StartFailed)),
            ("Cam", new RunResult(false, "cannot lay out this run", FailureClasses.StartFailed)),
            ("Dee", new RunResult(false, Reason, FailureClasses.Failed)),
            ("Eve", new RunResult(false, "wall-clock timeout (15 min)", FailureClasses.Timeout)),
            ("Fay", new RunResult(false, "stopped by the person", FailureClasses.Stopped)),
            ("Guy", new RunResult(false, rate, FailureClasses.Rate)),
            ("Hal", new RunResult(false, "The effective policy is refused: closed", FailureClasses.StartFailed)),
        })
            runner.On("Alpha/" + name, (_, _) => Task.FromResult(result));

        var engine = new BusEngine(db.OpenStore(), runner, new BusOptions { MaxConcurrentAgents = () => 8, SafetyPoll = TimeSpan.FromSeconds(30), IdleOffer = false });
        engine.Policies = policies;
        var terminals = new TerminalHub(new AppEvents());
        var ui = new UiRpc(engine, policies, new MemberLayouts(db.Dir, db.Dir, db.Dir), new FakeModelCredentials(),
            new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, engine), terminals);
        var rpc = new RpcDispatcher(new Yawble.Core.Sandboxing.SandboxPlatformInfo(), () => [], ui: ui);
        try
        {
            var teamId = await engine.CreateTeamAsync("Alpha", ct: Ct);
            var ada = await engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
            foreach (var name in new[] { "Ben", "Cam", "Dee", "Eve", "Fay", "Guy", "Hal" })
                await engine.AddMemberAsync("Alpha", name, ct: Ct);
            foreach (var name in new[] { "Ada", "Ben", "Cam", "Dee", "Eve", "Fay", "Guy", "Hal" })
                await engine.PersonTellAsync("Alpha", name, "job " + name, ct: Ct);
            await engine.StartAsync(Ct);
            await Wait.UntilAsync(
                async () => await engine.IsQuiescentAsync(Ct) && runner.AdmittedNames().Count(n => n == "Alpha/Ada") == 1
                    && new[] { "Ben", "Cam", "Dee", "Eve", "Fay", "Guy", "Hal" }.All(n => runner.AdmittedNames().Contains("Alpha/" + n)),
                "every outcome recorded", TimeSpan.FromSeconds(30));

            Assert.Equal(Reason, policies.PolicyRefusedStart(ada.Id));
            foreach (var name in new[] { "Ben", "Cam", "Dee", "Eve", "Fay", "Guy", "Hal" })
            {
                var id = (await engine.AgentCardsAsync(teamId, Ct)).Single(c => c.Member.Name == name).Member.Id;
                Assert.Null(policies.PolicyRefusedStart(id));
            }

            var wake = BatchText.TextOf((await engine.MessagesFromAsync(0, 1000, Ct)).First(m => m.Type == MessageTypes.Failed && m.Source == "Alpha/Ada"));
            Assert.StartsWith($"Ada cannot start: {Reason}.", wake);
            Assert.Contains("Guardrails", wake);
            Assert.Contains("Do not give Ada a new card until the policy changes.", wake);
            Assert.DoesNotContain("run failed", wake);
            Assert.Contains("run failed", BatchText.TextOf((await engine.MessagesFromAsync(0, 1000, Ct)).First(m => m.Source == "Alpha/Ben" && m.Type == MessageTypes.Failed)));

            var board = new BoardService(new BoardStore(db.ConnectionString), engine);
            JsonObject MemberState(string name)
            {
                var list = (board.DispatchAsync("board.list", new JsonObject { ["team"] = "Alpha" }, Ct).GetAwaiter().GetResult())!["cards"]!.AsArray();
                var rows = list.Select(n => n!.AsObject()).Where(n => n["member"]!.GetValue<string>() == name).ToList();
                Assert.NotEmpty(rows);
                // One member can have more than one card. The mark is the member's, so every card says the same thing.
                var state = rows[0]["memberState"]!.AsObject();
                Assert.All(rows, n =>
                {
                    var s = n["memberState"]!.AsObject();
                    Assert.Equal(state["policyRefusedStart"]!.GetValue<bool>(), s["policyRefusedStart"]!.GetValue<bool>());
                    Assert.Equal(state["lastRunFailureClass"]?.GetValue<string>(), s["lastRunFailureClass"]?.GetValue<string>());
                    Assert.Equal(state["lastRunReason"]?.GetValue<string>(), s["lastRunReason"]?.GetValue<string>());
                });
                return state;
            }
            var state = MemberState("Ada");
            Assert.True(state["policyRefusedStart"]!.GetValue<bool>());
            Assert.Equal(FailureClasses.StartFailed, state["lastRunFailureClass"]!.GetValue<string>());
            Assert.Equal(Reason, state["lastRunReason"]!.GetValue<string>());
            Assert.Equal("failed", state["attention"]!.GetValue<string>());
            Assert.False(MemberState("Ben")["policyRefusedStart"]!.GetValue<bool>());
            Assert.False(MemberState("Guy")["policyRefusedStart"]!.GetValue<bool>());

            var node = (await rpc.DispatchAsync("teams.agents", new JsonObject { ["teamId"] = teamId }, Ct))!.AsArray()
                .Single(n => n!["member"]!["name"]!.GetValue<string>() == "Ada")!;
            Assert.True(node["policyRefusedStart"]!.GetValue<bool>());
            Assert.Equal(Reason, node["lastRunReason"]!.GetValue<string>());
            Assert.Equal(FailureClasses.StartFailed, node["lastRunFailureClass"]!.GetValue<string>());

            using (var side = db.OpenStore())
            {
                var sneak = side.Append(new NewMessage(MessageTypes.Instruction(ada), BatchText.InstructionPayload("already queued"), MessageTypes.PersonSource));
                side.AddPending(ada.Qualified, sneak.Seq);
            }
            await engine.PumpPassAsync(Ct);
            // A held card stays pending, so the bus is not quiescent. One pump is the chance it had to start.
            Assert.Equal(1, runner.AdmittedNames().Count(n => n == "Alpha/Ada"));
            using (var side = db.OpenStore())
                Assert.NotEmpty(side.Pending(ada.Qualified, started: false));

            var before = (await engine.MessagesFromAsync(0, 2000, Ct)).Count(m => m.Type == MessageTypes.Instruction(ada));
            var refused = await Assert.ThrowsAsync<BusRefusal>(() => engine.PersonTellAsync("Alpha", "Ada", "another card", ct: Ct));
            Assert.Equal("policy_refused", refused.Code);
            Assert.Equal(Reason, refused.Message);
            Assert.Equal(before, (await engine.MessagesFromAsync(0, 2000, Ct)).Count(m => m.Type == MessageTypes.Instruction(ada)));
            Assert.Equal(1, runner.AdmittedNames().Count(n => n == "Alpha/Ada"));

            askManager = true;
            await engine.PersonTellAsync("Alpha", "Manager", "tell Ada", ct: Ct);
            // The held card is still pending, so wait for the refusal itself, not for the bus to go quiet.
            await Wait.UntilAsync(() => Task.FromResult(managerRefusal is not null), "the manager's tell was refused", TimeSpan.FromSeconds(20));
            Assert.Equal(Reason, managerRefusal);
            Assert.Equal(1, runner.AdmittedNames().Count(n => n == "Alpha/Ada"));

            policies.SaveGlobal(PolicyFixtures.Global, PolicyFixtures.Layout(TargetOs.Linux, AgentCli.Claude));
            policies.SaveOverride(ada.Id, PolicyFixtures.Override, PolicyFixtures.Layout(TargetOs.Linux, AgentCli.Claude, new MemberRef("Alpha", "Ada")));
            Assert.Null(policies.PolicyRefusedStart(ada.Id));
            var cleared = MemberState("Ada");
            Assert.False(cleared["policyRefusedStart"]!.GetValue<bool>());
            Assert.Equal(FailureClasses.StartFailed, cleared["lastRunFailureClass"]!.GetValue<string>());
            Assert.Equal(Reason, cleared["lastRunReason"]!.GetValue<string>());
            var clearedNode = (await rpc.DispatchAsync("teams.agents", new JsonObject { ["teamId"] = teamId }, Ct))!.AsArray()
                .Single(n => n!["member"]!["name"]!.GetValue<string>() == "Ada")!;
            Assert.False(clearedNode["policyRefusedStart"]!.GetValue<bool>());
            Assert.Equal(Reason, clearedNode["lastRunReason"]!.GetValue<string>());

            await engine.PumpPassAsync(Ct);
            await Wait.UntilAsync(
                async () => await engine.IsQuiescentAsync(Ct) && runner.AdmittedNames().Count(n => n == "Alpha/Ada") >= 2,
                "the held card ran after the save", TimeSpan.FromSeconds(20));
            Assert.Equal(Reason, policies.PolicyRefusedStart(ada.Id));

            policies.SaveOverride(ada.Id, PolicyFixtures.Override, PolicyFixtures.Layout(TargetOs.Linux, AgentCli.Claude, new MemberRef("Alpha", "Ada")));
            Assert.Null(policies.PolicyRefusedStart(ada.Id));
            await engine.PersonTellAsync("Alpha", "Ada", "after the save", ct: Ct);
            await Wait.UntilAsync(
                async () => await engine.IsQuiescentAsync(Ct) && runner.AdmittedNames().Count(n => n == "Alpha/Ada") >= 3,
                "a tell after the save ran", TimeSpan.FromSeconds(20));
            Assert.Equal(Reason, policies.PolicyRefusedStart(ada.Id));

            using var history = db.OpenStore();
            var runs = history.Runs().Where(r => r.MemberId == ada.Id).ToList();
            Assert.Equal(3, runs.Count);
            Assert.All(runs, r => Assert.Equal((FailureClasses.StartFailed, Reason), (r.FailureClass, r.Reason)));
        }
        finally
        {
            await engine.DisposeAsync();
        }
    }

    private static long Insert(TempDb db, string sql)
    {
        using var c = new SqliteConnection(db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return (long)cmd.ExecuteScalar()!;
    }

    private static long Member(TempDb db, long teamId, string name) =>
        Insert(db, $"INSERT INTO members (team_id, name, role, created_at) VALUES ({teamId}, '{name}', 'member', '2026-11-20T00:00:00Z') RETURNING id;");
}
