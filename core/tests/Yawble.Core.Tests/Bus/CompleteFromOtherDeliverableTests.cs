using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Xunit;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// deliverable_complete with <c>deliverable</c> and <c>personSaid</c>: the Manager completes another open deliverable of its
/// team on the person's own words. Every check runs on the named deliverable, the completion lands in its thread, the run's
/// own deliverable stays open. Fake runners only.
/// </summary>
public class CompleteFromOtherDeliverableTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Words = "plan A is finished";

    private sealed class Rig : IAsyncDisposable
    {
        public readonly TempDb Db = new();
        public readonly ScriptedRunner Runner = new();
        public BusEngine Engine = null!;
        public long A, B;
        /// <summary>What the Manager does in the deliverable named A (its first run), after the plan was told.</summary>
        public Func<RunContext, CancellationToken, Task> InA = (_, _) => Task.CompletedTask;
        /// <summary>What the Manager's run in B does: the tries, whose answers it records.</summary>
        public Func<RunContext, CancellationToken, Task> InB = (_, _) => Task.CompletedTask;
        public readonly List<string> Codes = [];
        public readonly List<Message> Completed = [];

        public async Task StartAsync(params string[] members)
        {
            Engine = new BusEngine(Db.OpenStore(), Runner, new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), Retros = false, IdleOffer = false, MaxConcurrentAgents = () => 4 });
            await Engine.CreateTeamAsync("Alpha", ct: Ct);
            foreach (var m in members) await Engine.AddMemberAsync("Alpha", m, ct: Ct);
            Runner.On("Alpha/Manager", async (run, ct) =>
            {
                var text = Payload.Field(run.Items[0], "text") ?? "";
                if (run.Items[0].Source == MessageTypes.PersonSource && text.StartsWith("plan A", StringComparison.Ordinal)) await InA(run, ct);
                else if (run.Items[0].Source == MessageTypes.PersonSource && text.StartsWith("Close", StringComparison.Ordinal)) await InB(run, ct);
                return RunResult.Ok;
            });
            await Engine.StartAsync(Ct);
            A = (await Engine.PersonTellAsync("Alpha", "Manager", "plan A: the parser", ct: Ct)).Seq;
        }

        /// <summary>The person tells the Manager to close A: a second deliverable, B, where its run makes the tries.</summary>
        public async Task RunBAsync(string text = "Close deliverable A, please")
        {
            B = (await Engine.PersonTellAsync("Alpha", "Manager", text, ct: Ct)).Seq;
            await Wait.UntilAsync(() => { lock (Codes) return Task.FromResult(Codes.Count > 0 && Codes.Count >= Expected); }, "the Manager's tries");
        }

        public int Expected = 1;

        /// <summary>One try: its answer's code ("ok" or the refusal's) is recorded.</summary>
        public async Task<string> TryAsync(RunContext run, long? deliverable, string? said, CancellationToken ct)
        {
            string code;
            try
            {
                var m = await run.DeliverableCompleteAsync("plan A delivered", deliverable, said, ct);
                lock (Completed) Completed.Add(m);
                code = "ok";
            }
            catch (BusRefusal r) { code = r.Code; }
            lock (Codes) Codes.Add(code);
            return code;
        }

        public async Task QuietAsync() => await Wait.UntilAsync(() => Engine.IsQuiescentAsync(Ct), "quiet");

        public bool Ended(long deliverable) { using var s = Db.OpenStore(); return s.DeliverableEnded(deliverable); }

        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync();
            Db.Dispose();
        }
    }

    [Fact]
    public async Task WithThePersonsWords_TheManagerCompletesAnotherDeliverable_InThatThread_AndItsOwnStaysOpen()
    {
        await using var rig = new Rig();
        await rig.StartAsync();
        await rig.QuietAsync();
        rig.InB = (run, ct) => rig.TryAsync(run, rig.A, "  Plan A  is FINISHED ", ct);
        await rig.RunBAsync("Close deliverable A, please: plan A is finished.");
        await rig.QuietAsync();

        Assert.Equal(["ok"], rig.Codes);
        var done = Assert.Single(rig.Completed);
        Assert.Equal(rig.A, done.CorrelationId);
        Assert.Equal(MessageTypes.DeliverableCompleted, done.Type);
        var payload = JsonNode.Parse(done.Payload)!;
        Assert.Equal("Plan A is FINISHED", (string?)payload["personSaid"]); // kept in the record, as the Manager gave it, spacing tidied
        Assert.Equal(rig.B, (long?)payload["completedFrom"]);
        Assert.True(rig.Ended(rig.A));
        Assert.False(rig.Ended(rig.B));
    }

    [Fact]
    public void TheToolTakesOptionalDeliverableAndPersonSaid_AndOnlyDeliveredIsRequired()
    {
        var tool = Yawble.Core.Gateway.McpBusServer.ToolList().Select(n => n!.AsObject()).Single(o => o["name"]!.GetValue<string>() == "deliverable_complete");
        var props = tool["inputSchema"]!["properties"]!;
        Assert.Equal("integer", props["deliverable"]!["type"]!.GetValue<string>());
        Assert.Equal("string", props["personSaid"]!["type"]!.GetValue<string>());
        Assert.Equal(["delivered"], tool["inputSchema"]!["required"]!.AsArray().Select(a => a!.GetValue<string>()));
        Assert.Contains(BusEngine.PersonSaidMinWords + " words", props["personSaid"]!["description"]!.GetValue<string>());
    }

    [Fact]
    public async Task WithoutDeliverable_NothingChanges_AndTheWordsAreNotRead()
    {
        await using var rig = new Rig();
        await rig.StartAsync();
        await rig.QuietAsync();
        rig.InB = async (run, ct) => { await rig.TryAsync(run, null, "words nobody said", ct); };
        await rig.RunBAsync();
        await rig.QuietAsync();

        Assert.Equal(["ok"], rig.Codes);
        Assert.Equal(rig.B, Assert.Single(rig.Completed).CorrelationId);
        Assert.Null(JsonNode.Parse(rig.Completed[0].Payload)!["personSaid"]);
        Assert.True(rig.Ended(rig.B));
        Assert.False(rig.Ended(rig.A));
    }

    [Fact]
    public async Task NamingTheRunsOwnDeliverable_IsThePlainCall()
    {
        await using var rig = new Rig();
        await rig.StartAsync();
        await rig.QuietAsync();
        rig.InB = (run, ct) => rig.TryAsync(run, run.Correlation, null, ct);
        await rig.RunBAsync();
        Assert.Equal(["ok"], rig.Codes);
        Assert.True(rig.Ended(rig.B) && !rig.Ended(rig.A));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("done")]
    [InlineData("it is done")]
    [InlineData("a b c d e f")]
    [InlineData("the")]
    [InlineData("plan A is finished, and then some more that the person never typed")]
    public async Task WithoutTheWords_OrTooShortOrNotSaid_ItIsRefused_AndNothingEnds(string? said)
    {
        await using var rig = new Rig();
        await rig.StartAsync();
        await rig.QuietAsync();
        rig.InB = (run, ct) => rig.TryAsync(run, rig.A, said, ct);
        await rig.RunBAsync("Close deliverable A, please: plan A is finished.");
        await rig.QuietAsync();

        Assert.Equal(["no_person_words"], rig.Codes);
        Assert.False(rig.Ended(rig.A));
        Assert.Empty(rig.Completed);
    }

    [Fact]
    public async Task WordsOnlyAnAgentWrote_DoNotCount_EvenWhenItQuotesThePerson()
    {
        await using var rig = new Rig();
        await rig.StartAsync("Dev");
        rig.Runner.On("Alpha/Dev", (run, ct) => Task.FromResult(RunResult.Ok));
        await rig.QuietAsync();
        rig.InB = async (run, ct) =>
        {
            await run.TellAsync("Dev", "FYI the person said: the parser ships on friday", null, ct); // an agent's message, quoting
            await rig.TryAsync(run, rig.A, "the parser ships on friday", ct);
        };
        await rig.RunBAsync();
        await rig.QuietAsync();

        Assert.Equal(["no_person_words"], rig.Codes);
        Assert.False(rig.Ended(rig.A));
    }

    [Fact]
    public async Task WordsThePersonSaidToAnotherTeam_DoNotCount()
    {
        await using var rig = new Rig();
        await rig.StartAsync();
        await rig.Engine.CreateTeamAsync("Beta", ct: Ct);
        rig.Runner.On("Beta/Manager", (run, ct) => Task.FromResult(RunResult.Ok));
        await rig.Engine.PersonTellAsync("Beta", "Manager", "the zebra project is finished", ct: Ct);
        await rig.QuietAsync();
        rig.InB = (run, ct) => rig.TryAsync(run, rig.A, "the zebra project is finished", ct);
        await rig.RunBAsync();
        Assert.Equal(["no_person_words"], rig.Codes);
    }

    [Fact]
    public async Task AnotherTeamsDeliverable_IsRefused_EvenWithWordsTheTeamHeard()
    {
        await using var rig = new Rig();
        await rig.StartAsync();
        await rig.Engine.CreateTeamAsync("Beta", ct: Ct);
        rig.Runner.On("Beta/Manager", (run, ct) => Task.FromResult(RunResult.Ok));
        var z = (await rig.Engine.PersonTellAsync("Beta", "Manager", "plan Z: the zebra", ct: Ct)).Seq;
        await rig.QuietAsync();
        rig.InB = (run, ct) => rig.TryAsync(run, z, "Close deliverable A, please", ct);
        await rig.RunBAsync();
        await rig.QuietAsync();

        Assert.Equal(["no_such_deliverable"], rig.Codes);
        Assert.False(rig.Ended(z));
    }

    [Fact]
    public async Task ANumberThatIsNoDeliverableRoot_IsRefused()
    {
        await using var rig = new Rig();
        await rig.StartAsync();
        await rig.QuietAsync();
        rig.InB = (run, ct) => rig.TryAsync(run, 999999, Words, ct);
        await rig.RunBAsync("Close deliverable A, please: plan A is finished.");
        Assert.Equal(["no_such_deliverable"], rig.Codes);
    }

    [Fact]
    public async Task OnlyTheManager_MayNameAnotherDeliverable()
    {
        await using var rig = new Rig();
        await rig.StartAsync("Dev");
        rig.Runner.On("Alpha/Dev", async (run, ct) => { await rig.TryAsync(run, rig.A, Words, ct); return RunResult.Ok; });
        await rig.QuietAsync();
        rig.InB = async (run, ct) => await run.TellAsync("Dev", "try to close A", null, ct);
        await rig.RunBAsync("Close deliverable A, please: plan A is finished.");
        await rig.QuietAsync();

        Assert.Equal(["not_manager"], rig.Codes);
        Assert.False(rig.Ended(rig.A));
    }

    [Fact]
    public async Task ANamedDeliverableThatAlreadyEnded_IsRefused()
    {
        await using var rig = new Rig();
        await rig.StartAsync();
        await rig.QuietAsync();
        rig.Expected = 2;
        rig.InB = async (run, ct) =>
        {
            await rig.TryAsync(run, rig.A, Words, ct);
            await rig.TryAsync(run, rig.A, Words, ct);
        };
        await rig.RunBAsync("Close deliverable A, please: plan A is finished.");
        Assert.Equal(["ok", "already_declared"], rig.Codes);
    }

    [Fact]
    public async Task ANamedDeliverableWithATesterFail_IsRefused_AndItsOwnDeliverablesFailsAreNotTheOnesRead()
    {
        await using var rig = new Rig();
        rig.Runner.On("Alpha/TesterGary", async (run, ct) => { await run.HandbackAsync("FAIL: card 61 the Save button does nothing", ct); return RunResult.Ok; });
        // The Manager's first run, in A, tells the tester, whose FAIL comes back into A.
        rig.InA = async (run, ct) => await run.TellAsync("TesterGary", "verify card 61", 61, ct);
        await rig.StartAsync("TesterGary");
        await rig.QuietAsync();
        rig.InB = (run, ct) => rig.TryAsync(run, rig.A, Words, ct);
        await rig.RunBAsync("Close deliverable A, please: plan A is finished.");
        await rig.QuietAsync();

        Assert.Equal(["tester_fail"], rig.Codes);
        Assert.False(rig.Ended(rig.A));
    }

    [Fact]
    public async Task ANamedDeliverableWithRunningWork_IsRefusedAsBusy()
    {
        await using var rig = new Rig();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        rig.Runner.On("Alpha/Dev", async (run, ct) =>
        {
            Interlocked.Increment(ref started);
            await release.Task.WaitAsync(ct);
            return RunResult.Ok;
        });
        rig.InA = async (run, ct) => await run.TellAsync("Dev", "build the parser", null, ct);
        await rig.StartAsync("Dev");
        await Wait.UntilAsync(() => Task.FromResult(Volatile.Read(ref started) == 1), "Dev runs in A");
        rig.InB = (run, ct) => rig.TryAsync(run, rig.A, Words, ct);
        await rig.RunBAsync("Close deliverable A, please: plan A is finished.");
        Assert.Equal(["busy"], rig.Codes);
        Assert.False(rig.Ended(rig.A));
        release.SetResult();
        await rig.QuietAsync();
    }
}
