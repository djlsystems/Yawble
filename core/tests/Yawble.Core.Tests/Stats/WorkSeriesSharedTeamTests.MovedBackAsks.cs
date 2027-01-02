using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Xunit;

namespace Yawble.Core.Tests.Stats;

/// <summary>A team that moved away and came back: a question open at the move is asked once, and a goal has each deliverable once.</summary>
public sealed partial class WorkSeriesSharedTeamTests
{
    private const string Question = "MIT or Apache?";

    private static void AskInTheOpenOne(Computer pc) =>
        pc.Say(pc.Deliverable("Alpha", 3), MessageTypes.NeedsDecision, "Alpha/Cy", $$"""{"question":"{{Question}}"}""");

    /// <summary>Alpha moves to the other computer and comes back, this many times.</summary>
    private async Task ThereAndBackAsync(Computer old, Computer other, int times = 1)
    {
        await other.Engine.ImportTeamAsync(await ExportAsync(old), null, Ct);
        for (var i = 0; i < times; i++)
        {
            if (i > 0) await BackAsync(old, other);
            await BackAsync(other, old);
        }
    }

    /// <summary>The open questions as each place counts them: org.summary, the overview's number and its entries, and the team's Needs you list.</summary>
    private async Task<(int Summary, int Overview, int Entries, int NeedsYou)> AskedAsync(Computer pc)
    {
        var overview = await pc.Call("app.overview");
        return ((await SummaryAsync(pc))["needsYou"]!["decisions"]!.GetValue<int>(),
            overview["needsYou"]!.GetValue<int>(),
            overview["alerts"]!.AsArray().Count(a => a!["kind"]!.GetValue<string>() == "question"),
            (await pc.List("bus.decisions", $$"""{"teamId":{{pc.TeamId("Alpha")}}}""")).Count);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AQuestionOpenAtTheMove_IsAskedOnceAfterTheTeamIsBack_AndItsAnswerReachesTheTeam(int times)
    {
        var (old, other) = await SeededAsync();
        AskInTheOpenOne(old);
        EndHostRuns(old);
        Assert.Equal((1, 1, 1, 1), await AskedAsync(old));
        await ThereAndBackAsync(old, other, times);

        Assert.Equal(times + 1, old.Scalar("SELECT count(*) FROM messages WHERE type = $t;", ("$t", MessageTypes.NeedsDecision))); // the log keeps them all
        Assert.Equal((1, 1, 1, 1), await AskedAsync(old));
        // Both reads give the same question: the one in the team's own deliverable.
        var deliverable = old.Deliverable("Alpha", 3);
        var question = Assert.Single(old.Store.OpenDecisions("Alpha"));
        Assert.Equal(deliverable, question.CorrelationId);
        Assert.Equal(question.Seq, Assert.Single(old.Store.OpenDecisionsByTeam()["Alpha"]).Seq);

        var shown = Assert.Single(await old.List("bus.decisions", $$"""{"teamId":{{old.TeamId("Alpha")}}}"""))!;
        await old.Call("bus.answer", new JsonObject { ["teamId"] = old.TeamId("Alpha"), ["seq"] = shown["seq"]!.DeepClone(), ["text"] = "MIT" }.ToJsonString());

        var answer = old.Store.Deliverable(deliverable)[^1];
        Assert.Equal((MessageTypes.InstructionPrefix + "Alpha/Cy", MessageTypes.PersonSource, (long?)question.Seq), (answer.Type, answer.Source, answer.CausationSeq));
        Assert.Contains("MIT", answer.Payload);
        Assert.Equal((0, 0, 0, 0), await AskedAsync(old));
    }

    [Fact]
    public async Task AQuestionAnsweredOnTheOtherComputer_IsNotOpenWhenTheTeamIsBack()
    {
        var (old, other) = await SeededAsync();
        AskInTheOpenOne(old);
        EndHostRuns(old);
        await other.Engine.ImportTeamAsync(await ExportAsync(old), null, Ct);
        other.Say(other.Deliverable("Alpha", 3), MessageTypes.InstructionPrefix + "Alpha/Cy", MessageTypes.PersonSource, """{"text":"MIT"}""");
        await BackAsync(other, old);

        Assert.Equal((0, 0, 0, 0), await AskedAsync(old));
    }

    [Fact]
    public async Task ADeletedTeamsQuestion_WithNoneBack_OrANewTeamOfItsName_IsOpenAsBefore()
    {
        var (old, _) = await SeededAsync();
        AskInTheOpenOne(old);
        var asked = Assert.Single(old.Store.OpenDecisions("Alpha")).Seq;
        await DeleteAsync(old);
        Assert.Equal(asked, Assert.Single(old.Store.OpenDecisions("Alpha")).Seq);

        await old.Engine.CreateTeamAsync("Alpha", ct: Ct);
        await old.Engine.AddMemberAsync("Alpha", "Cy", ct: Ct);
        // The new team has deliverables of the same numbers, which are not the deleted team's.
        for (var i = 0; i < 3; i++) old.Tell("Alpha", "Cy");
        Assert.NotEqual(0, old.Deliverable("Alpha", 3));
        Assert.Equal(asked, Assert.Single(old.Store.OpenDecisions("Alpha")).Seq);
        Assert.Equal((1, 1, 1, 1), await AskedAsync(old));
    }

    [Fact]
    public async Task TheOpenQuestions_TakeOneStatement_UntilADeletedTeamLeftOne_AndThenNoMoreForMoreQuestions()
    {
        var (old, other) = await SeededAsync();
        int Statements(Action read)
        {
            var count = 0;
            old.Store.Statement = _ => count++;
            try { read(); }
            finally { old.Store.Statement = null; }
            return count;
        }
        AskInTheOpenOne(old);
        Assert.Equal((1, 1), (Statements(() => old.Store.OpenDecisions("Alpha")), Statements(() => old.Store.OpenDecisionsByTeam())));

        EndHostRuns(old);
        await ThereAndBackAsync(old, other);
        var one = Statements(() => old.Store.OpenDecisionsByTeam());
        await BackAsync(old, other);
        AskInTheOpenOne(other);
        await BackAsync(other, old);
        Assert.Equal(2, old.Store.OpenDecisions("Alpha").Count); // the second one was asked there
        Assert.Equal((one, one), (Statements(() => old.Store.OpenDecisions("Alpha")), Statements(() => old.Store.OpenDecisionsByTeam())));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AGoalsDeliverablesAndTime_AreTheSameAfterTheTeamIsBack(int times)
    {
        var (old, other) = await SeededAsync();
        EndHostRuns(old);
        var goal = await old.Engine.SaveGoalAsync(null, "Launch", null, Ct);
        await old.Engine.AssignGoalAsync(old.Deliverable("Alpha", 1), goal.Goal.Id, Ct);
        static object Of(int total, int open, object time) => (total, open, time);
        async Task<(object Goal, object Unassigned)> Goals()
        {
            var all = await old.Engine.GoalsOverviewAsync(Ct);
            var mine = Assert.Single(all.Goals);
            return (Of(mine.Total, mine.Open, mine.Time), Of(all.Unassigned.Total, all.Unassigned.Open, all.Unassigned.Time));
        }
        var before = await Goals();
        Assert.Equal(1, Assert.Single((await old.Engine.GoalsOverviewAsync(Ct)).Goals).Total);
        var left = old.Deliverable("Alpha", 1);
        await ThereAndBackAsync(old, other, times);

        Assert.Equal(before, await Goals());
        // The one the deleted copy left can still be given a goal by its id.
        Assert.Equal("Launch", (await old.Engine.AssignGoalAsync(left, goal.Goal.Id, Ct))?.Name);
        Assert.Equal(1, await old.Engine.DeleteGoalAsync(goal.Goal.Id, Ct));
    }
}
