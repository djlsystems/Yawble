using Yawble.Core.Bus;
using Yawble.Core.Tests.Policy;
using Xunit;

namespace Yawble.Core.Tests.Bus;

/// <summary>"Pause and let current work finish": the draining and drained states, the state the team had before, the way back, and a restart in the middle.</summary>
public class TeamDrainTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static BusEngine Engine(TempDb db, ScriptedRunner runner) =>
        new(db.OpenStore(), runner, new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false }) { DrainPoll = TimeSpan.FromMilliseconds(10) };

    private static async Task<(TempDb Db, BusEngine Engine)> Team(ScriptedRunner runner)
    {
        var db = new TempDb();
        var engine = Engine(db, runner);
        await engine.CreateTeamAsync("Alpha", ct: Ct);
        await engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        await engine.StartAsync(Ct);
        return (db, engine);
    }

    private static ScriptedRunner Stuck(TaskCompletionSource<RunResult> release) =>
        new ScriptedRunner().On("Alpha/Ada", async (_, ct) =>
        {
            try { return await release.Task.WaitAsync(ct); }
            catch (OperationCanceledException) { return RunResult.Ok; }
        });

    [Fact]
    public async Task AnIdleTeamDrainsAtOnce_AndStaysPaused()
    {
        var (db, engine) = await Team(new ScriptedRunner());
        using (db)
        await using (engine)
        {
            var status = await engine.DrainTeamAsync("Alpha", Ct);
            Assert.Equal(("draining", "running"), (status.State, status.Prior));
            Assert.True(await engine.WaitDrainedAsync("Alpha", Ct));
            var after = await engine.DrainStatusAsync("Alpha", Ct);
            Assert.Equal(("drained", "running"), (after.State, after.Prior));
            Assert.True(Assert.Single(await engine.TeamsAsync(Ct)).Paused);
        }
    }

    [Fact]
    public async Task ADrainWaitsForTheRunGoing_NamesIt_AndStartsNothingNew()
    {
        var release = new TaskCompletionSource<RunResult>();
        var runner = Stuck(release);
        var (db, engine) = await Team(runner);
        using (db)
        await using (engine)
        {
            await engine.PersonTellAsync("Alpha", "Ada", "long job", ct: Ct);
            await Wait.UntilAsync(() => runner.Admitted.Count == 1, "Ada running");
            await engine.DrainTeamAsync("Alpha", Ct);
            await engine.PersonTellAsync("Alpha", "Ada", "and this", ct: Ct);
            await Task.Delay(200, Ct);
            var waiting = await engine.DrainStatusAsync("Alpha", Ct);
            Assert.Equal("draining", waiting.State);
            Assert.Equal(["Ada's run"], waiting.Waiting);
            Assert.Single(runner.Admitted);

            release.SetResult(RunResult.Ok);
            Assert.True(await engine.WaitDrainedAsync("Alpha", Ct));
            await Task.Delay(200, Ct);
            Assert.Single(runner.Admitted); // the second instruction waits in place
        }
    }

    [Fact]
    public async Task CancelWhilePausing_PutsARunningTeamBackToRunning()
    {
        var release = new TaskCompletionSource<RunResult>();
        var runner = Stuck(release);
        var (db, engine) = await Team(runner);
        using (db)
        await using (engine)
        {
            await engine.PersonTellAsync("Alpha", "Ada", "long job", ct: Ct);
            await Wait.UntilAsync(() => runner.Admitted.Count == 1, "Ada running");
            await engine.DrainTeamAsync("Alpha", Ct);
            var back = await engine.CancelDrainAsync("Alpha", Ct);
            Assert.Equal("none", back.State);
            Assert.False(Assert.Single(await engine.TeamsAsync(Ct)).Paused);
            release.SetResult(RunResult.Ok);
        }
    }

    [Fact]
    public async Task ATeamThatWasPaused_IsLeftPausedWhenItsDrainIsCancelled()
    {
        var release = new TaskCompletionSource<RunResult>();
        var runner = Stuck(release);
        var (db, engine) = await Team(runner);
        using (db)
        await using (engine)
        {
            await engine.PersonTellAsync("Alpha", "Ada", "long job", ct: Ct);
            await Wait.UntilAsync(() => runner.Admitted.Count == 1, "Ada running");
            await engine.PauseTeamAsync("Alpha", Ct);
            var status = await engine.DrainTeamAsync("Alpha", Ct);
            Assert.Equal("paused", status.Prior);
            await engine.CancelDrainAsync("Alpha", Ct);
            Assert.True(Assert.Single(await engine.TeamsAsync(Ct)).Paused);
            release.SetResult(RunResult.Ok);
        }
    }

    [Fact]
    public async Task CancelIsRefusedOnceDrained_ButRestoreGoesBack_AndResumeEndsTheDrain()
    {
        var (db, engine) = await Team(new ScriptedRunner());
        using (db)
        await using (engine)
        {
            await engine.DrainTeamAsync("Alpha", Ct);
            Assert.True(await engine.WaitDrainedAsync("Alpha", Ct));
            Assert.Equal("drained", (await Assert.ThrowsAsync<BusRefusal>(() => engine.CancelDrainAsync("Alpha", Ct))).Code);

            await engine.RestoreDrainAsync("Alpha", Ct);
            Assert.False(Assert.Single(await engine.TeamsAsync(Ct)).Paused);

            await engine.DrainTeamAsync("Alpha", Ct);
            await engine.WaitDrainedAsync("Alpha", Ct);
            await engine.ResumeTeamAsync("Alpha", Ct);
            Assert.Equal("none", (await engine.DrainStatusAsync("Alpha", Ct)).State);
            Assert.False(Assert.Single(await engine.TeamsAsync(Ct)).Paused);
        }
    }

    [Fact]
    public async Task ResumeAndArchiveAreRefusedWhileDraining()
    {
        var release = new TaskCompletionSource<RunResult>();
        var runner = Stuck(release);
        var (db, engine) = await Team(runner);
        using (db)
        await using (engine)
        {
            await engine.PersonTellAsync("Alpha", "Ada", "long job", ct: Ct);
            await Wait.UntilAsync(() => runner.Admitted.Count == 1, "Ada running");
            await engine.DrainTeamAsync("Alpha", Ct);
            Assert.Equal("draining", (await Assert.ThrowsAsync<BusRefusal>(() => engine.ResumeTeamAsync("Alpha", Ct))).Code);
            Assert.Equal("draining", (await Assert.ThrowsAsync<BusRefusal>(() => engine.ArchiveTeamAsync("Alpha", Ct))).Code);
            release.SetResult(RunResult.Ok);
        }
    }

    [Fact]
    public async Task AFlushThatFails_PutsTheTeamBackAsItWas()
    {
        var (db, engine) = await Team(new ScriptedRunner());
        using (db)
        await using (engine)
        {
            engine.FlushTeam = _ => throw new IOException("disk full");
            await engine.DrainTeamAsync("Alpha", Ct);
            Assert.False(await engine.WaitDrainedAsync("Alpha", Ct));
            Assert.Equal("none", (await engine.DrainStatusAsync("Alpha", Ct)).State);
            Assert.False(Assert.Single(await engine.TeamsAsync(Ct)).Paused);
        }
    }

    [Fact]
    public async Task StoppingTheWork_LetsAStuckDrainFinish()
    {
        var release = new TaskCompletionSource<RunResult>();
        var runner = Stuck(release);
        var (db, engine) = await Team(runner);
        using (db)
        await using (engine)
        {
            await engine.PersonTellAsync("Alpha", "Ada", "long job", ct: Ct);
            await Wait.UntilAsync(() => runner.Admitted.Count == 1, "Ada running");
            await engine.DrainTeamAsync("Alpha", Ct);
            Assert.Equal(1, await engine.StopDrainWorkAsync("Alpha", Ct));
            Assert.True(await engine.WaitDrainedAsync("Alpha", Ct));
        }
    }

    [Fact]
    public async Task ARestartInTheMiddleOfADrain_KeepsItAndFinishesIt_WithThePriorState()
    {
        var release = new TaskCompletionSource<RunResult>();
        var runner = Stuck(release);
        var db = new TempDb();
        using (db)
        {
            var engine = Engine(db, runner);
            await engine.CreateTeamAsync("Alpha", ct: Ct);
            await engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
            await engine.StartAsync(Ct);
            await engine.PersonTellAsync("Alpha", "Ada", "long job", ct: Ct);
            await Wait.UntilAsync(() => runner.Admitted.Count == 1, "Ada running");
            await engine.DrainTeamAsync("Alpha", Ct);
            await engine.DisposeAsync(); // the app closes with the run still going

            await using var again = Engine(db, new ScriptedRunner());
            await again.StartAsync(Ct);
            Assert.True(await again.WaitDrainedAsync("Alpha", Ct));
            var status = await again.DrainStatusAsync("Alpha", Ct);
            Assert.Equal(("drained", "running"), (status.State, status.Prior));
            Assert.True(Assert.Single(await again.TeamsAsync(Ct)).Paused);
        }
    }
}
