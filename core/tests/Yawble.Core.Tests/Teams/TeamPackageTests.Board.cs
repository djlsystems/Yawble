using System.Text.Json.Nodes;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>What an import does to the board: the imported thread is never applied over the imported cards.</summary>
public partial class TeamPackageTests
{
    private static BoardService BoardOf(Computer pc) => new(new BoardStore(pc.Db.ConnectionString), pc.Engine);

    private static long Say(Computer pc, string type, string source, long? deliverable, string payload) =>
        new BusStore(pc.Db.ConnectionString).Append(new NewMessage(type, payload, source, deliverable)).Seq;

    private static long Told(Computer pc, string team, string member, long? deliverable = null) =>
        Say(pc, MessageTypes.InstructionPrefix + team + "/" + member, team + "/Manager", deliverable, """{"text":"do the work"}""");

    private static CardRow CardFor(Computer pc, string team, string member) =>
        Assert.Single(new BoardStore(pc.Db.ConnectionString).Cards(team), c => c.Member == member);

    private static List<(string At, string Source, string Kind, string Text)> TrailOf(Computer pc, long card) =>
        [.. new BoardStore(pc.Db.ConnectionString).Trail(card).Select(t => (t.At, t.Source, t.Kind, t.Text))];

    /// <summary>
    /// A deliverable with three cards: Ada's was blocked and the person moved it to Done, Bea's was blocked and the Manager
    /// moved it to Done, the tester's was never tested and so was left out of Done when the deliverable was declared complete.
    /// </summary>
    private async Task<(Computer Source, long TeamId)> SourceWithMovedCards()
    {
        var pc = await NewComputer("moved-source");
        var id = await pc.Engine.CreateTeamAsync("Alpha", ct: Ct);
        foreach (var name in new[] { "Ada", "Bea", "TesterTess" }) await pc.Engine.AddMemberAsync("Alpha", name, ct: Ct);
        await pc.Engine.DrainTeamAsync("Alpha", Ct);
        var work = Told(pc, "Alpha", "Ada");
        Told(pc, "Alpha", "Bea", work);
        Told(pc, "Alpha", "TesterTess", work);
        Say(pc, MessageTypes.Blocked, "Alpha/Ada", work, """{"reason":"a host is not allowed"}""");
        Say(pc, MessageTypes.Blocked, "Alpha/Bea", work, """{"reason":"a tool is missing"}""");
        Say(pc, MessageTypes.Progress, "Alpha/TesterTess", work, """{"status":"reading"}""");
        var board = BoardOf(pc);
        await board.ProjectAsync(Ct);
        await board.DispatchAsync("board.move", new JsonObject { ["id"] = CardFor(pc, "Alpha", "Ada").Id, ["lane"] = Lanes.Done }, Ct);
        var bea = CardFor(pc, "Alpha", "Bea");
        board.Store.Save(bea with { Lane = Lanes.Done, Placed = true });
        board.Store.AddTrail(bea.Id, "Manager", "moved", "Moved to Done");
        Say(pc, MessageTypes.DeliverableCompleted, MessageTypes.HostSource, work, """{"delivered":"all of it"}""");
        await board.ProjectAsync(Ct);
        Assert.Equal(Lanes.Done, CardFor(pc, "Alpha", "Ada").Lane);
        Assert.Equal(Lanes.Done, CardFor(pc, "Alpha", "Bea").Lane);
        Assert.NotEqual(Lanes.Done, CardFor(pc, "Alpha", "TesterTess").Lane);
        return (pc, id);
    }

    /// <summary>The target's board before the import: none has read anything, it lags behind its own messages, or it is at the head.</summary>
    [Theory]
    [InlineData("no row")]
    [InlineData("lagging")]
    [InlineData("head")]
    public async Task AnImport_NeverAppliesTheImportedThreadAgain_AndTheTargetsOwnMessagesAreAppliedOnce(string cursor)
    {
        var (source, id) = await SourceWithMovedCards();
        var file = Export(source, id);
        var target = await NewComputer("target");
        var board = BoardOf(target);
        if (cursor != "no row")
        {
            await target.Engine.CreateTeamAsync("Beta", ct: Ct);
            await target.Engine.AddMemberAsync("Beta", "Bob", ct: Ct);
            await target.Engine.DrainTeamAsync("Beta", Ct);
            var own = Told(target, "Beta", "Bob");
            if (cursor == "lagging") await board.ProjectAsync(Ct);
            Say(target, MessageTypes.Progress, "Beta/Bob", own, """{"status":"writing"}""");
            if (cursor == "head") await board.ProjectAsync(Ct);
        }

        await target.Engine.ImportTeamAsync(file, null, Ct);
        await board.ProjectAsync(Ct);
        await board.ProjectAsync(Ct);

        foreach (var member in new[] { "Ada", "Bea", "TesterTess" })
        {
            var was = CardFor(source, "Alpha", member);
            var now = CardFor(target, "Alpha", member);
            Assert.Equal((was.Status, was.Lane), (now.Status, now.Lane));
            Assert.Equal(TrailOf(source, was.Id), TrailOf(target, now.Id));
        }
        var left = CardFor(target, "Alpha", "TesterTess");
        Assert.Single(TrailOf(target, left.Id), t => t.Kind == LeftOutCards.TrailKind);
        Assert.Equal(left.Id, Assert.Single(Assert.Single(board.LeftOutEntries()).Cards).Id);
        if (cursor != "no row")
            Assert.Equal(["told", "progress"], TrailOf(target, CardFor(target, "Beta", "Bob").Id).Select(t => t.Kind));
    }

    [Fact]
    public async Task AnExport_BringsTheBoardUpToDateFirst_SoAnUnreadMessageIsNotLost()
    {
        var pc = await NewComputer("unread-source");
        var id = await pc.Engine.CreateTeamAsync("Alpha", ct: Ct);
        await pc.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        await pc.Engine.DrainTeamAsync("Alpha", Ct);
        pc.Engine.Board = BoardOf(pc);
        var work = Told(pc, "Alpha", "Ada");
        Say(pc, MessageTypes.Progress, "Alpha/Ada", work, """{"status":"writing"}""");
        var file = Export(pc, id);
        var target = await NewComputer("target");

        await target.Engine.ImportTeamAsync(file, null, Ct);
        await BoardOf(target).ProjectAsync(Ct);

        var card = CardFor(target, "Alpha", "Ada");
        Assert.Equal(("running", Lanes.InProgress), (card.Status, card.Lane));
        Assert.Equal(["told", "progress"], TrailOf(target, card.Id).Select(t => t.Kind));
    }
}
