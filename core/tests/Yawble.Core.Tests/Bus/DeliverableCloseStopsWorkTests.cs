using System.Text.Json;
using Yawble.Core.Bus;
using Xunit;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// Closing or expiring a deliverable ends its work: what is queued in it is dropped, what runs in it is stopped (recorded
/// stopped with the end as the reason), and nothing queued before the end starts afterwards. A new word from the person
/// still reopens it.
/// </summary>
public class DeliverableCloseStopsWorkTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(TempDb Db, BusEngine Engine)> Team(ScriptedRunner runner, int slots = 4, TimeProvider? clock = null)
    {
        var db = new TempDb();
        var engine = new BusEngine(clock is null ? db.OpenStore() : new BusStore(db.ConnectionString, clock), runner,
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false, MaxConcurrentAgents = () => slots });
        await engine.CreateTeamAsync("Alpha", ct: Ct);
        await engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        await engine.AddMemberAsync("Alpha", "Bob", ct: Ct);
        return (db, engine);
    }

    private static int Count(Message m, string field) => JsonDocument.Parse(m.Payload).RootElement.GetProperty(field).GetInt32();

    private static Message Ending(TempDb db, long root, string type)
    {
        using var store = db.OpenStore();
        return Assert.Single(store.Deliverable(root), m => m.Type == type);
    }

    [Fact]
    public async Task ClosingDropsTheQueuedWork_ItsRunNeverStarts_AndThePayloadCountsIt()
    {
        // One slot, held by Bob in another deliverable: Ada's two instructions wait in the queue when the person closes hers.
        var releaseBob = new TaskCompletionSource();
        var runner = new ScriptedRunner().On("Alpha/Bob", async (_, ct) => { await releaseBob.Task.WaitAsync(ct); return RunResult.Ok; });
        var (db, engine) = await Team(runner, slots: 1);
        using (db)
        await using (engine)
        {
            await engine.StartAsync(Ct);
            await engine.PersonTellAsync("Alpha", "Bob", "the other job", ct: Ct);
            await Wait.UntilAsync(() => runner.Admitted.Count == 1, "Bob running");
            var root = await engine.PersonTellAsync("Alpha", "Ada", "fix the build", ct: Ct);
            await engine.PersonTellAsync("Alpha", "Ada", "and the docs", root.Seq, Ct);
            await Wait.UntilAsync(async () => (await engine.TeamStatusAsync("Alpha", Ct)).Single(s => s.Name == "Ada") is { State: "queued", QueuedInstructions: 2 }, "Ada queued");

            var closed = await engine.CloseDeliverableAsync("Alpha", root.Seq, "not needed", Ct);
            Assert.Equal((2, 0), (Count(closed, "queuedDropped"), Count(closed, "runsStopped")));
            using (var store = db.OpenStore())
            {
                Assert.DoesNotContain(store.Pending(), p => p.Correlation == root.Seq);
                Assert.Empty(store.Queue()); // Ada's place went with her only work
            }
            Assert.Equal("idle", (await engine.TeamStatusAsync("Alpha", Ct)).Single(s => s.Name == "Ada").State);

            releaseBob.SetResult();
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");
            Assert.DoesNotContain("Alpha/Ada", runner.AdmittedNames());
            using (var store = db.OpenStore()) Assert.True(store.DeliverableEnded(root.Seq));
        }
    }

    [Fact]
    public async Task ClosingStopsARunningRun_RecordedStoppedWithTheReason_AndItsEndStartsNothing()
    {
        var runner = new ScriptedRunner().On("Alpha/Ada", async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return RunResult.Ok; });
        var (db, engine) = await Team(runner);
        using (db)
        await using (engine)
        {
            await engine.StartAsync(Ct);
            var root = await engine.PersonTellAsync("Alpha", "Ada", "long job", ct: Ct);
            await Wait.UntilAsync(() => runner.Admitted.Count == 1, "Ada running");

            var closed = await engine.CloseDeliverableAsync("Alpha", root.Seq, null, Ct);
            Assert.Equal((0, 1), (Count(closed, "queuedDropped"), Count(closed, "runsStopped")));
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");

            var failed = Ending(db, root.Seq, MessageTypes.Failed);
            Assert.Equal((FailureClasses.Stopped, BusEngine.ClosedReason), (Payload.Field(failed, "failureClass"), Payload.Field(failed, "reason")));
            // Her run's ending row would have woken the Manager in the closed deliverable: it is dropped, nothing starts.
            Assert.Equal(["Alpha/Ada"], runner.AdmittedNames());
            using (var store = db.OpenStore())
            {
                var run = Assert.Single(store.Runs());
                Assert.Equal(("failed", BusEngine.ClosedReason), (run.State, run.Reason));
                Assert.True(store.DeliverableEnded(root.Seq));
                Assert.Empty(store.Pending());
                var teamId = store.TeamIdOf("Alpha")!.Value;
                var card = (await engine.AgentCardsAsync(teamId, Ct)).Single(c => c.Member.Name == "Ada");
                Assert.True(card.LastRunStopped);
                Assert.Equal(BusEngine.ClosedReason, card.LastRunReason);
            }
        }
    }

    [Fact]
    public async Task ARunStillFinishingAfterTheClose_IsRefusedItsToolCalls_AndDoesNotReopenIt()
    {
        var refusals = new List<BusRefusal>();
        var runner = new ScriptedRunner().On("Alpha/Ada", async (run, ct) =>
        {
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException)
            {
                // The agent races the close: its tell and hand-back arrive after the end was recorded.
                try { await run.TellAsync("Manager", "done with the build", CancellationToken.None); } catch (BusRefusal r) { refusals.Add(r); }
                try { await run.HandbackAsync("built it", CancellationToken.None); } catch (BusRefusal r) { refusals.Add(r); }
                throw;
            }
            return RunResult.Ok;
        });
        var (db, engine) = await Team(runner);
        using (db)
        await using (engine)
        {
            await engine.StartAsync(Ct);
            var root = await engine.PersonTellAsync("Alpha", "Ada", "build it", ct: Ct);
            await Wait.UntilAsync(() => runner.Admitted.Count == 1, "Ada running");
            await engine.CloseDeliverableAsync("Alpha", root.Seq, null, Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");

            Assert.Equal(2, refusals.Count);
            Assert.All(refusals, r =>
            {
                Assert.Equal("deliverable_ended", r.Code);
                Assert.Contains("this deliverable was closed", r.Message);
            });
            using var store = db.OpenStore();
            Assert.True(store.DeliverableEnded(root.Seq));
            Assert.DoesNotContain(store.Deliverable(root.Seq), m => m.Type == MessageTypes.Handback || m.Type == MessageTypes.InstructionPrefix + "Alpha/Manager");
            Assert.Equal(["Alpha/Ada"], runner.AdmittedNames());
        }
    }

    [Fact]
    public async Task ARunTheRunnerReportsFailedInItsOwnWords_IsRecordedStoppedByTheClose_AndNotRetried()
    {
        var runner = new ScriptedRunner().On("Alpha/Ada", async (_, ct) =>
        {
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { return new RunResult(false, "the agent never started", FailureClasses.NotStarted); }
            return RunResult.Ok;
        });
        var (db, engine) = await Team(runner);
        using (db)
        await using (engine)
        {
            await engine.StartAsync(Ct);
            var root = await engine.PersonTellAsync("Alpha", "Ada", "long job", ct: Ct);
            await Wait.UntilAsync(() => runner.Admitted.Count == 1, "Ada running");
            await engine.CloseDeliverableAsync("Alpha", root.Seq, null, Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");

            var failed = Ending(db, root.Seq, MessageTypes.Failed);
            Assert.Equal((FailureClasses.Stopped, BusEngine.ClosedReason), (Payload.Field(failed, "failureClass"), Payload.Field(failed, "reason")));
            Assert.Equal(["Alpha/Ada"], runner.AdmittedNames());
        }
    }

    [Fact]
    public async Task WorkPublishedBeforeTheClose_ButNotYetDelivered_NeverStarts()
    {
        // The engine is not started: the tell is in the log but not yet a delivery, so the close has nothing to drop. The
        // scheduler drops it when it would start it.
        var runner = new ScriptedRunner();
        var (db, engine) = await Team(runner);
        using (db)
        await using (engine)
        {
            var root = await engine.PersonTellAsync("Alpha", "Ada", "fix the build", ct: Ct);
            var closed = await engine.CloseDeliverableAsync("Alpha", root.Seq, null, Ct);
            Assert.Equal((0, 0), (Count(closed, "queuedDropped"), Count(closed, "runsStopped")));

            await engine.StartAsync(Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");
            Assert.Empty(runner.AdmittedNames());
            using var store = db.OpenStore();
            Assert.Empty(store.Pending());
            Assert.True(store.DeliverableEnded(root.Seq));
        }
    }

    [Fact]
    public async Task APersonTellAfterTheClose_ReopensAndRuns_ButNotWhatWasQueuedBeforeTheEnd()
    {
        var runner = new ScriptedRunner();
        var (db, engine) = await Team(runner);
        using (db)
        await using (engine)
        {
            var root = await engine.PersonTellAsync("Alpha", "Ada", "the old ask", ct: Ct);
            await engine.CloseDeliverableAsync("Alpha", root.Seq, null, Ct);
            var again = await engine.PersonTellAsync("Alpha", "Ada", "the new ask", root.Seq, Ct);
            using (var store = db.OpenStore()) Assert.False(store.DeliverableEnded(root.Seq)); // reopened

            await engine.StartAsync(Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");
            var ada = runner.Admitted.Where(r => r.Member.Name == "Ada").OrderBy(r => r.RunId).First();
            Assert.Equal([again.Seq], ada.Items.Select(i => i.Seq));

            // And once it is quiet, a closed deliverable the person tells again runs as before.
            await engine.CloseDeliverableAsync("Alpha", root.Seq, null, Ct);
            var before = runner.Admitted.Count(r => r.Member.Name == "Ada");
            await engine.PersonTellAsync("Alpha", "Ada", "one more thing", root.Seq, Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet again");
            Assert.Equal(before + 1, runner.Admitted.Count(r => r.Member.Name == "Ada"));
        }
    }

    [Fact]
    public async Task Expiry_RecordsTheCounts_AndWorkQueuedBeforeItNeverStarts()
    {
        var clock = new DeliverableExpiryTests.ManualClock(new DateTimeOffset(2026, 11, 17, 9, 0, 0, TimeSpan.Zero));
        var runner = new ScriptedRunner();
        var (db, engine) = await Team(runner, clock: clock);
        using (db)
        await using (engine)
        {
            // Not started: the tell is not yet a delivery, so nothing works the deliverable and it expires.
            var root = await engine.PersonTellAsync("Alpha", "Ada", "look into the flaky test", ct: Ct);
            clock.Advance(TimeSpan.FromDays(4));
            Assert.Equal(1, await engine.SweepExpiryAsync(clock.Now, Ct));
            var expired = Ending(db, root.Seq, MessageTypes.DeliverableExpired);
            Assert.Equal((0, 0), (Count(expired, "queuedDropped"), Count(expired, "runsStopped")));

            await engine.StartAsync(Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");
            Assert.Empty(runner.AdmittedNames());
            using var store = db.OpenStore();
            Assert.True(store.DeliverableEnded(root.Seq));
        }
    }

    [Fact]
    public async Task AQuestionFromAStoppedRunAfterTheClose_IsRefused_AndIsNeitherOpenNorOld()
    {
        BusRefusal? refused = null;
        var runner = new ScriptedRunner().On("Alpha/Ada", async (run, ct) =>
        {
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException)
            {
                try { await run.NeedsDecisionAsync("MIT or Apache?", CancellationToken.None); } catch (BusRefusal r) { refused = r; }
                throw;
            }
            return RunResult.Ok;
        });
        var (db, engine) = await Team(runner);
        using (db)
        await using (engine)
        {
            await engine.StartAsync(Ct);
            var root = await engine.PersonTellAsync("Alpha", "Ada", "build it", ct: Ct);
            await Wait.UntilAsync(() => runner.Admitted.Count == 1, "Ada running");
            await engine.CloseDeliverableAsync("Alpha", root.Seq, null, Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");

            Assert.Equal("deliverable_ended", refused?.Code);
            Assert.Empty(await engine.OpenDecisionsAsync("Alpha", Ct));
            Assert.Empty(await engine.OldDecisionsAsync("Alpha", Ct));
            using var store = db.OpenStore();
            Assert.DoesNotContain(store.Deliverable(root.Seq), m => m.Type == MessageTypes.NeedsDecision);
            Assert.True(store.DeliverableEnded(root.Seq));
        }
    }

    [Fact]
    public async Task AQuestionAfterTheRunCompletedItsDeliverable_IsNotRaised()
    {
        BusRefusal? refused = null;
        var runner = new ScriptedRunner().On("Alpha/Ada", async (run, ct) =>
        {
            await run.DeliverableCompleteAsync("done", ct);
            try { await run.NeedsDecisionAsync("MIT or Apache?", ct); } catch (BusRefusal r) { refused = r; }
            return RunResult.Ok;
        });
        var (db, engine) = await Team(runner);
        using (db)
        await using (engine)
        {
            await engine.StartAsync(Ct);
            var root = await engine.PersonTellAsync("Alpha", "Ada", "add a licence", ct: Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");

            Assert.Equal("not_raised", refused?.Code);
            Assert.Empty(await engine.OpenDecisionsAsync("Alpha", Ct));
            Assert.Empty(await engine.OldDecisionsAsync("Alpha", Ct));
            using var store = db.OpenStore();
            Assert.DoesNotContain(store.Deliverable(root.Seq), m => m.Type == MessageTypes.NeedsDecision);
        }
    }

    [Fact]
    public void DropQueuedWorkOf_DropsOnlyThatDeliverablesUnstartedWork_AndOnlyThePlacesItAloneHeld()
    {
        using var db = new TempDb();
        using var store = db.OpenStore();
        var teamId = store.CreateTeam("Alpha");
        var ada = store.AddMember(teamId, "Ada", MemberRole.Member, "claude");
        var bob = store.AddMember(teamId, "Bob", MemberRole.Member, "claude");
        var closing = store.Append(new NewMessage(MessageTypes.Instruction(ada), "{\"text\":\"one\"}", MessageTypes.PersonSource));
        var other = store.Append(new NewMessage(MessageTypes.Instruction(bob), "{\"text\":\"two\"}", MessageTypes.PersonSource));
        var bobsToo = store.Append(new NewMessage(MessageTypes.Instruction(bob), "{\"text\":\"three\"}", MessageTypes.PersonSource, closing.Seq));
        store.AddPending(ada.Qualified, closing.Seq);
        store.AddPending(bob.Qualified, other.Seq);
        store.AddPending(bob.Qualified, bobsToo.Seq);
        store.Enqueue(ada.Id);
        store.Enqueue(bob.Id);

        Assert.Equal(2, store.DropQueuedWorkOf(closing.Seq));
        Assert.Equal([(bob.Qualified, other.Seq)], store.Pending().Select(p => (p.Subscriber, p.Seq)));
        Assert.Equal([bob.Id], store.Queue().Select(q => q.MemberId)); // Bob still has other work: he keeps his place
        Assert.Equal(0, store.DropQueuedWorkOf(closing.Seq));
    }
}
