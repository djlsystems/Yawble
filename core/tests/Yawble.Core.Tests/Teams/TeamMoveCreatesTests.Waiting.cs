using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;

namespace Yawble.Core.Tests.Teams;

/// <summary>A team with instructions still waiting for a member: they are not work, so they do not stop a move, its undo or its finish.</summary>
public partial class TeamMoveCreatesTests
{
    private const string Ada = "Alpha/Ada";

    /// <summary>Tells Ada of a paused team and waits until the instruction is a delivery of theirs.</summary>
    private static async Task Waiting(Pc pc, string text = "still to do")
    {
        var told = await pc.Engine.PersonTellAsync("Alpha", "Ada", text, ct: Ct);
        await Wait.UntilAsync(() => Task.FromResult(pc.Count("SELECT count(*) FROM pending_deliveries WHERE started = 0 AND seq = $s", ("$s", told.Seq)) == 1), "the instruction to wait");
    }

    private static long Unstarted(Pc pc) => pc.Count("SELECT count(*) FROM pending_deliveries WHERE started = 0");

    private static int Runs(Pc pc) => pc.Runner.AdmittedNames().Count(n => n == Ada);

    /// <summary>Ada works until the returned source is completed.</summary>
    private static async Task<TaskCompletionSource> Working(Pc pc)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pc.Runner.On(Ada, async (_, ct) => { await done.Task.WaitAsync(ct); return RunResult.Ok; });
        await pc.Engine.ResumeTeamAsync("Alpha", Ct);
        await pc.Engine.PersonTellAsync("Alpha", "Ada", "work now", ct: Ct);
        await Wait.UntilAsync(() => Task.FromResult(Runs(pc) == 1), "Ada to run");
        return done;
    }

    private static List<string> MovedOutLines(Pc pc) => [.. pc.Engine.Audit!.Recent(500).Where(r => r.Method == "teams.movedOut").Select(r => r.Outcome)];

    [Fact]
    public async Task AWaitingInstruction_GoesWithTheMove_AndIsDeliveredOnce()
    {
        var m = await NewMove();
        await m.Source.Engine.PauseTeamAsync("Alpha", Ct);
        await Waiting(m.Source);

        await Send(m, secrets: false, links: false);
        var ready = await Receive(m, links: false);

        Assert.True(ready!.Ok, string.Join(", ", ready.Failed) + "\n" + m.Target.AllLog);
        Assert.Equal("active", m.In.Activate(MoveId));
        Assert.Equal(0, Runs(m.Target));
        await m.Target.Engine.ResumeTeamAsync("Alpha", Ct);
        await Wait.UntilAsync(() => Task.FromResult(Runs(m.Target) == 1 && m.Target.Count("SELECT count(*) FROM pending_deliveries") == 0), "the instruction to be delivered");
        Assert.Equal(1, Runs(m.Target));
    }

    [Fact]
    public async Task AFailedMove_WithAWaitingInstruction_LeavesNoTeamOnTheNewComputer()
    {
        var m = await NewMove();
        await m.Source.Engine.PauseTeamAsync("Alpha", Ct);
        await Waiting(m.Source);
        await Send(m, secrets: false, links: false);
        var waitingThere = 0L;
        m.Cloud.OnProgress = (state, _) =>
        {
            if (state != "verifying") return;
            waitingThere = Unstarted(m.Target);
            throw new InvalidOperationException("the check fails");
        };

        var ready = await Receive(m, links: false);

        Assert.False(ready!.Ok);
        Assert.Equal(1, waitingThere);
        Assert.Equal(0, m.Target.Count("SELECT count(*) FROM teams"));
        Assert.Equal(0, Unstarted(m.Target));
    }

    [Theory]
    [InlineData(false)] // a staged move that is cancelled
    [InlineData(true)] // the later try of an undo that left the team
    public async Task TakingBack_ATeamWithAWaitingInstruction_RemovesIt(bool later)
    {
        var (m, _) = await ToTakeBack(later);
        await Waiting(m.Target);

        await TakeBack(m, later);

        Assert.Equal((0, 0, 0, 0, 0), Here(m));
        Assert.Equal(0, Unstarted(m.Target));
    }

    [Fact]
    public async Task TakingBack_ATeamWhoseMemberWorks_IsStillRefused()
    {
        var m = await Arrived();
        var done = await Working(m.Target);

        Assert.Equal("restored", await m.In.CancelAsync(MoveId, "test", Ct));

        Assert.Equal(1, Here(m).Teams);
        Assert.Contains(m.Target.Log, l => l.Contains("Alpha could not be removed (not_quiet)", StringComparison.Ordinal));
        done.SetResult();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // one more is told once the package is made
    public async Task TheFinish_ArchivesATeamWithWaitingInstructions_AndTakesThemOffIt(bool toldAfter)
    {
        var m = await NewMove();
        await m.Source.Engine.PauseTeamAsync("Alpha", Ct);
        await Waiting(m.Source);
        await Send(m, secrets: false, links: false);
        if (toldAfter) await Waiting(m.Source, "told too late");
        var messages = m.Source.Count("SELECT count(*) FROM messages");

        Assert.Equal("moved", await m.Out.FinishAsync(MoveId, Ct));
        Assert.Equal("moved", await m.Out.FinishAsync(MoveId, Ct));

        Assert.Equal(1, m.Source.Count("SELECT count(*) FROM teams WHERE archived_at IS NOT NULL"));
        Assert.Equal(0, Unstarted(m.Source));
        Assert.Equal(messages, m.Source.Count("SELECT count(*) FROM messages"));
        Assert.Equal(
            [toldAfter
                ? "moved out to Birch; removed 2 waiting instructions, 1 of them told after the team was packed, which the new team does not have"
                : "moved out to Birch; removed 1 waiting instruction"],
            MovedOutLines(m.Source));

        // Taken out of the archive and resumed, the old team does none of it again; it can also be deleted.
        await m.Source.Engine.UnarchiveTeamAsync("Alpha", Ct);
        await m.Source.Engine.ResumeTeamAsync("Alpha", Ct);
        Assert.True((await m.Source.Engine.TeamQuietAsync("Alpha", Ct)).Quiet);
        Assert.Equal(0, Runs(m.Source));
        await m.Source.Engine.ArchiveTeamAsync("Alpha", Ct);
        await m.Source.Engine.DeleteTeamAsync("Alpha", Ct);
        Assert.Equal(0, m.Source.Count("SELECT count(*) FROM teams"));
    }

    [Fact]
    public async Task TheFinish_IsStillRefused_WhileAMemberWorks()
    {
        var m = await NewMove();
        await Send(m, secrets: false, links: false);
        var done = await Working(m.Source);

        var refused = await Assert.ThrowsAsync<MoveRefusal>(() => m.Out.FinishAsync(MoveId, Ct));

        Assert.Equal("not_quiet", refused.Code);
        Assert.Contains("Ada is running", refused.Message);
        Assert.Equal(0, m.Source.Count("SELECT count(*) FROM teams WHERE archived_at IS NOT NULL"));
        Assert.Equal("uploaded", m.Out.StateOf(MoveId));
        done.SetResult();
    }

    [Fact]
    public async Task ThePersonsArchiveAndDelete_StillRefuseATeamWithAWaitingInstruction()
    {
        var (pc, _, _) = await Source();
        await pc.Engine.PauseTeamAsync("Alpha", Ct);
        await Waiting(pc);

        const string refusal = "'Alpha' is not quiet: Ada has 1 instruction waiting. Wait for that work to finish, or stop it, then try again. Nothing was changed.";
        Assert.Equal(refusal, (await Assert.ThrowsAsync<BusRefusal>(() => pc.Engine.ArchiveTeamAsync("Alpha", Ct))).Message);
        Assert.Equal(refusal, (await Assert.ThrowsAsync<BusRefusal>(() => pc.Engine.DeleteTeamAsync("Alpha", Ct))).Message);
        Assert.False((await pc.Engine.TeamQuietAsync("Alpha", Ct)).Quiet);
        Assert.Equal(1, Unstarted(pc));
    }
}
