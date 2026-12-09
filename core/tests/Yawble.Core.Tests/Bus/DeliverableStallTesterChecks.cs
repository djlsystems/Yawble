using System.Collections.Concurrent;
using Xunit;
using Yawble.Core.Bus;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// The stall watcher through the composed engine, for what the pure-rule tests leave to the engine's reads: the app log line
/// of each nudge and raise (with every condition seen), a question to the person and a script run of the team each keeping
/// a deliverable from being nudged, and the raise telling the screens (the Needs you notification) exactly once.
/// Fakes only: a temp database, a fake clock, a scripted runner.
/// </summary>
public class DeliverableStallTesterChecks
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset T0 = new(2031, 3, 4, 21, 45, 0, TimeSpan.Zero);
    private static readonly TimeSpan Grace = TimeSpan.FromMinutes(5);

    private static async Task<(TempDb Db, DeliverableExpiryTests.ManualClock Clock, BusEngine Engine, ConcurrentQueue<string> Log)> Engine()
    {
        var db = new TempDb();
        var clock = new DeliverableExpiryTests.ManualClock(T0);
        var log = new ConcurrentQueue<string>();
        var engine = new BusEngine(new BusStore(db.ConnectionString, clock), new ScriptedRunner(),
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false, MaxConcurrentAgents = () => 4, Log = log.Enqueue });
        await engine.CreateTeamAsync("Alpha", ct: Ct);
        await engine.AddMemberAsync("Alpha", "Dev", ct: Ct);
        await engine.StartAsync(Ct);
        return (db, clock, engine, log);
    }

    private static async Task Quiet(BusEngine engine) => await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");

    private static IReadOnlyList<Message> ThreadOf(TempDb db, long id)
    {
        using var s = db.OpenStore();
        return s.Deliverable(id);
    }

    [Fact]
    public async Task TheNudgeAndTheRaise_EachWriteOneAppLogLine_WithEveryConditionSeen_AndTheRaiseTellsTheScreensOnce()
    {
        var (db, clock, engine, log) = await Engine();
        using (db)
        await using (engine)
        {
            var raises = 0;
            engine.StallRaised = _ => Interlocked.Increment(ref raises);
            var root = await engine.PersonTellAsync("Alpha", "Manager", "plan the work", ct: Ct);
            await Quiet(engine);

            Assert.Equal(0, await engine.CheckStallsAsync(clock.Now, Ct));
            Assert.DoesNotContain(log, l => l.Contains("stalled,", StringComparison.Ordinal)); // within the grace: no line
            Assert.Equal(1, await engine.CheckStallsAsync(clock.Now + Grace, Ct));
            var nudged = Assert.Single(log, l => l.Contains($"deliverable {root.Seq} of Alpha: stalled, nudged", StringComparison.Ordinal));
            Assert.Contains("Alpha/Manager", nudged);
            foreach (var c in new[] { "waitsOnPerson", "memberRunning", "runQueued", "pendingAsk", "hostTaskApproval", "hostRun", "scriptRun", "wakeDue", "resumeDue", "teamPaused", "noFreeSlot" })
                Assert.Contains($"{c}=no", nudged);
            Assert.Equal(0, raises);

            await Quiet(engine); // the Manager's answering run ends and moves nothing
            Assert.Equal(1, await engine.CheckStallsAsync(clock.Now + Grace, Ct));
            var raised = Assert.Single(log, l => l.Contains($"deliverable {root.Seq} of Alpha: stalled, raised to the person", StringComparison.Ordinal));
            Assert.Contains("left the same dead end", raised);
            Assert.Contains("noFreeSlot=no", raised);
            Assert.Equal(1, raises);

            foreach (var hours in new[] { 1, 5, 48 })
                Assert.Equal(0, await engine.CheckStallsAsync(clock.Now.AddHours(hours), Ct));
            Assert.Equal(1, raises);
            Assert.Single(log, l => l.Contains("stalled, raised", StringComparison.Ordinal));
            Assert.Single(log, l => l.Contains("stalled, nudged", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task AQuestionToThePerson_InTheThread_KeepsItFromBeingNudged_UntilThePersonAnswers()
    {
        var (db, clock, engine, _) = await Engine();
        using (db)
        await using (engine)
        {
            var root = await engine.PersonTellAsync("Alpha", "Manager", "plan the work", ct: Ct);
            await Quiet(engine);
            using (var s = db.OpenStore())
                s.Append(new NewMessage(MessageTypes.NeedsDecision, """{"summary":"which one?","question":"which one?"}""", "Alpha/Manager", ThreadOf(db, root.Seq)[^1].Seq));

            Assert.Equal(0, await engine.CheckStallsAsync(clock.Now, Ct));
            Assert.Equal(0, await engine.CheckStallsAsync(clock.Now.AddHours(3), Ct));
            Assert.Null((await engine.StallOfAsync(root.Seq, Ct))!.StalledSince);
            Assert.DoesNotContain(ThreadOf(db, root.Seq), DeliverableStallRules.IsNudge);
        }
    }

    [Fact]
    public async Task AScriptRunOfTheTeam_KeepsItFromBeingNudged_AndItsEndLetsTheStallBeSeen()
    {
        var (db, clock, engine, _) = await Engine();
        using (db)
        await using (engine)
        {
            var going = true;
            engine.ScriptRunGoing = _ => going;
            var root = await engine.PersonTellAsync("Alpha", "Manager", "plan the work", ct: Ct);
            await Quiet(engine);

            Assert.Equal(0, await engine.CheckStallsAsync(clock.Now, Ct));
            Assert.Equal(0, await engine.CheckStallsAsync(clock.Now.AddHours(1), Ct));
            Assert.DoesNotContain(ThreadOf(db, root.Seq), DeliverableStallRules.IsNudge);

            going = false;
            var t = clock.Now.AddHours(2);
            Assert.Equal(0, await engine.CheckStallsAsync(t, Ct));
            Assert.Equal(1, await engine.CheckStallsAsync(t + Grace, Ct));
            Assert.Single(ThreadOf(db, root.Seq), DeliverableStallRules.IsNudge);
        }
    }
}
