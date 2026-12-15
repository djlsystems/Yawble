using Yawble.Core.Agents.Profiles;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Xunit;

namespace Yawble.Core.Tests.Bus;

/// <summary>Removing a member hands its work over: cards, unmerged commits and unchecked verdicts are listed, cards reassigned, verdicts kept, the removal logged.</summary>
public class MemberHandOverTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Rig(TempDb Db, BusEngine Engine, BoardStore Board, AgentChangeLog Log, MemberRow Ada, MemberRow Ben, long Open, long Done, long Reviewed) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() { await Engine.DisposeAsync(); Db.Dispose(); }
    }

    private static async Task<Rig> Make(int unmerged = 3)
    {
        var db = new TempDb();
        var engine = new BusEngine(db.OpenStore(), new ScriptedRunner(), new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false });
        var board = new BoardStore(db.ConnectionString);
        var log = new AgentChangeLog(db.ConnectionString);
        engine.Board = new BoardService(board, engine);
        engine.AgentChanges = log;
        engine.UnmergedCommitsProbe = (m, _) => Task.FromResult(m.Name == "Ada" ? unmerged : 0);
        await engine.CreateTeamAsync("Alpha", ct: Ct);
        await engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        await engine.AddMemberAsync("Alpha", "Ben", ct: Ct);
        var rows = await engine.AllMemberRowsAsync(Ct);
        var ada = rows.Single(m => m.Team == "Alpha" && m.Name == "Ada");
        var ben = rows.Single(m => m.Team == "Alpha" && m.Name == "Ben");
        var open = board.AddCard("Alpha", "Ada", null, "Open card", "", "running", Lanes.InProgress, null);
        var done = board.AddCard("Alpha", "Ada", null, "Finished card", "", "done", Lanes.Done, null);
        var reviewed = board.AddCard("Alpha", "Ben", null, "Reviewed card", "", "running", Lanes.InProgress, null);
        board.AddTrail(reviewed.Id, "Ada", "verdict", "FAIL 9: the mask is missing");
        return new Rig(db, engine, board, log, ada, ben, open.Id, done.Id, reviewed.Id);
    }

    [Fact]
    public async Task TheHandOver_ListsUnfinishedCardsUnmergedCommitsAndUncheckedVerdicts()
    {
        await using var rig = await Make();
        var h = await rig.Engine.MemberHandOverAsync(rig.Ada.Id, Ct);

        Assert.Equal([rig.Open], h.Cards.Select(c => c.Id)); // the Done card is not unfinished
        Assert.Equal(3, h.UnmergedCommits);
        Assert.Equal("members/alpha/ada", h.Branch, ignoreCase: true);
        var verdict = Assert.Single(h.Verdicts);
        Assert.Equal(rig.Reviewed, verdict.Card);
        Assert.Contains("FAIL 9", verdict.Line);
        Assert.Contains("Ben", h.CanTakeOver);
        Assert.Contains("Manager", h.CanTakeOver);
        Assert.DoesNotContain("Ada", h.CanTakeOver);
        Assert.False(h.IsEmpty);
    }

    [Fact]
    public async Task Removing_WithANewOwner_ReassignsTheCards_KeepsTheVerdict_AndLogsTheRemoval()
    {
        await using var rig = await Make();
        var h = await rig.Engine.RemoveMemberAsync(rig.Ada.Id, Ct, "Ben");

        Assert.Equal([rig.Open], h.Cards.Select(c => c.Id));
        Assert.DoesNotContain(await rig.Engine.AllMemberRowsAsync(Ct), m => m.Id == rig.Ada.Id);
        Assert.Equal("Ben", rig.Board.Card(rig.Open)!.Member);
        Assert.Contains(rig.Board.Trail(rig.Open), t => t.Kind == "handed over" && t.Text.Contains("handed over to Ben"));
        Assert.Equal(rig.Ada.Name, rig.Board.Trail(rig.Reviewed).First(t => t.Kind == "verdict").Source); // still Ada's, by name
        Assert.Contains(rig.Board.Trail(rig.Reviewed), t => t.Kind == "note" && t.Text.Contains("Ada was removed") && t.Text.Contains("not been re-checked"));
        Assert.Equal("Ada", rig.Board.Card(rig.Done)!.Member); // finished work stays as it was

        var removal = Assert.Single(rig.Log.HistoryOfMember("Alpha", "Ada"), c => c.ToAgent == "");
        Assert.Contains("removed", removal.Detail);
        Assert.Contains("handed over to Ben", removal.Detail);
        Assert.Contains("3 unmerged commit(s)", removal.Detail);
    }

    [Fact]
    public async Task Removing_WithNoNewOwner_LeavesTheCardsUnassigned_AwaitingTheManager()
    {
        await using var rig = await Make();
        await rig.Engine.RemoveMemberAsync(rig.Ada.Id, Ct);
        var card = rig.Board.Card(rig.Open)!;
        Assert.Null(card.Member);
        Assert.True(card.AwaitingManager);
        Assert.Contains(rig.Board.Trail(rig.Open), t => t.Kind == "handed over" && t.Text.Contains("waits for the Manager"));
    }

    [Fact]
    public async Task Removing_WithAnUnknownNewOwner_IsRefused_AndRemovesNothing()
    {
        await using var rig = await Make();
        var e = await Assert.ThrowsAsync<BusRefusal>(() => rig.Engine.RemoveMemberAsync(rig.Ada.Id, Ct, "Nobody"));
        Assert.Equal("no_such_member", e.Code);
        Assert.Contains(await rig.Engine.AllMemberRowsAsync(Ct), m => m.Id == rig.Ada.Id);
        Assert.Equal("Ada", rig.Board.Card(rig.Open)!.Member);
    }

    [Fact]
    public async Task AMemberWithNothingOpen_HasAnEmptyHandOver()
    {
        await using var rig = await Make(unmerged: 0);
        rig.Board.Save(rig.Board.Card(rig.Open)! with { Lane = Lanes.Done });
        var h = await rig.Engine.MemberHandOverAsync(rig.Ada.Id, Ct);
        Assert.Empty(h.Cards);
        Assert.Equal(0, h.UnmergedCommits);
    }
}
