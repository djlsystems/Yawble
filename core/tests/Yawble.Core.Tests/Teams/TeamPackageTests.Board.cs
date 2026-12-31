using System.Text.Json.Nodes;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Storage;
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
        // A hand-back makes a marker on the timeline.
        Say(pc, MessageTypes.Handback, "Alpha/Bea", work, """{"delivered":"half of it"}""");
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

    private const string Repair = "0132_replayed_board_history";

    private static void RunRepair(Computer pc)
    {
        pc.Exec("DELETE FROM schema_migrations WHERE name = $n;", ("$n", Repair));
        SchemaMigrator.Migrate(pc.Db.ConnectionString);
    }

    /// <summary>A team imported before the fix: nothing held the board off the imported messages, so it applied them all again; the file had no end message.</summary>
    private async Task<(Computer Source, Computer Target)> ImportedAndReplayed()
    {
        var (source, id) = await SourceWithMovedCards();
        var target = await NewComputer("target");
        await target.Engine.ImportTeamAsync(WithoutEnds(Export(source, id)), null, Ct);
        target.Exec("DELETE FROM app_meta WHERE key = 'board.importedMessages';");
        await BoardOf(target).ProjectAsync(Ct);
        return (source, target);
    }

    private const string TimelineTwins =
        "SELECT count(*) FROM (SELECT 1 FROM board_timeline WHERE kind <> 'state' " +
        "GROUP BY card_id, deliverable, member, kind, at, until, category, done, marker HAVING count(*) > 1);";

    private static string Everything(Computer pc) => pc.Text(
        """
        SELECT (SELECT group_concat(concat_ws('|', id, status, lane, placed, updated_at), char(10)) FROM (SELECT * FROM board_cards ORDER BY id))
            || (SELECT group_concat(concat_ws('|', id, card_id, at, source, kind, text), char(10)) FROM (SELECT * FROM board_trail ORDER BY id))
            || (SELECT group_concat(concat_ws('|', id, card_id, kind, at, until, category, marker), char(10)) FROM (SELECT * FROM board_timeline ORDER BY id));
        """)!;

    [Fact]
    public async Task TheRepair_MovesAnUndoneCardBackToDone_KeepsEachReplayedLineOnce_AndChangesNothingTheSecondTime()
    {
        var (source, target) = await ImportedAndReplayed();
        var ada = CardFor(target, "Alpha", "Ada");
        Assert.NotEqual(Lanes.Done, ada.Lane);
        Assert.True(TrailOf(target, ada.Id).Count > TrailOf(source, CardFor(source, "Alpha", "Ada").Id).Count);
        Assert.NotEqual(0, target.Scalar(TimelineTwins));

        RunRepair(target);

        foreach (var member in new[] { "Ada", "Bea" })
        {
            var now = CardFor(target, "Alpha", member);
            Assert.Equal(("done", Lanes.Done, true), (now.Status, now.Lane, now.Placed));
            var trail = TrailOf(target, now.Id);
            Assert.Equal(TrailOf(source, CardFor(source, "Alpha", member).Id), trail.SkipLast(1));
            Assert.Equal((BoardProjector.BoardSource, "done"), (trail[^1].Source, trail[^1].Kind));
        }
        // Never moved: its doubled lines go, and it stays where it is.
        var tess = CardFor(target, "Alpha", "TesterTess");
        Assert.NotEqual(Lanes.Done, tess.Lane);
        Assert.Equal(TrailOf(source, CardFor(source, "Alpha", "TesterTess").Id), TrailOf(target, tess.Id));
        Assert.Equal(0, target.Scalar(TimelineTwins));

        var after = Everything(target);
        RunRepair(target);
        Assert.Equal(after, Everything(target));
    }

    [Fact]
    public async Task TheRepair_LeavesACardThatHadNewWorkAfterTheMove()
    {
        var (_, target) = await ImportedAndReplayed();
        var work = target.Scalar("SELECT deliverable FROM board_cards WHERE member = 'Ada';");
        Told(target, "Alpha", "Ada", work);
        Say(target, MessageTypes.Blocked, "Alpha/Bea", work, """{"reason":"still missing"}""");
        await BoardOf(target).ProjectAsync(Ct);
        var before = new[] { CardFor(target, "Alpha", "Ada"), CardFor(target, "Alpha", "Bea") };

        RunRepair(target);

        foreach (var was in before)
        {
            var now = CardFor(target, "Alpha", was.Member!);
            Assert.Equal((was.Status, was.Lane), (now.Status, now.Lane));
            Assert.NotEqual(Lanes.Done, now.Lane);
        }
    }

    [Fact]
    public async Task TheRepair_DoesNotTouchCardsThatWereNeverReplayed()
    {
        var (source, _) = await SourceWithMovedCards();
        var board = BoardOf(source);
        // Moved to Done and then told new work, and moved back out of Done by hand.
        Told(source, "Alpha", "Ada", source.Scalar("SELECT deliverable FROM board_cards WHERE member = 'Ada';"));
        await board.ProjectAsync(Ct);
        await board.DispatchAsync("board.move", new JsonObject { ["id"] = CardFor(source, "Alpha", "Bea").Id, ["lane"] = Lanes.Todo }, Ct);
        var before = Everything(source);

        RunRepair(source);

        Assert.Equal(before, Everything(source));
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
