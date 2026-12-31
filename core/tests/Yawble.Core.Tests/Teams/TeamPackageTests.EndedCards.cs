using System.Text.Json.Nodes;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Storage;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// Cards an old import took out of Done after their deliverable ended (closed, completed, expired, or accepted over a
/// FAIL): migration 0134 puts them back, on the same proof 0132 asks for, and leaves every other card alone.
/// </summary>
public partial class TeamPackageTests
{
    private const string EndRepair = "0134_replayed_deliverable_end";

    private static void RunMigrations(Computer pc, params string[] again)
    {
        foreach (var name in again) pc.Exec("DELETE FROM schema_migrations WHERE name = $n;", ("$n", name));
        SchemaMigrator.Migrate(pc.Db.ConnectionString);
    }

    /// <summary>
    /// A deliverable with two cards, each waiting on the person (Needs You) when it ended: the end moved both to Done with a
    /// trail line of its own. <paramref name="how"/>: closed, completed, expired or accepted (a FAIL the person accepted).
    /// </summary>
    private async Task<(Computer Source, long TeamId, long Work)> SourceEndedWhileBlocked(string how)
    {
        var pc = await NewComputer("ended-source-" + how);
        var id = await pc.Engine.CreateTeamAsync("Alpha", ct: Ct);
        foreach (var name in new[] { "Ada", "Bea" }) await pc.Engine.AddMemberAsync("Alpha", name, ct: Ct);
        await pc.Engine.DrainTeamAsync("Alpha", Ct);
        var work = Told(pc, "Alpha", "Ada");
        Told(pc, "Alpha", "Bea", work);
        Say(pc, MessageTypes.Blocked, "Alpha/Ada", work, """{"reason":"a host is not allowed"}""");
        Say(pc, MessageTypes.Blocked, "Alpha/Bea", work, """{"reason":"a tool is missing"}""");
        var board = BoardOf(pc);
        await board.ProjectAsync(Ct);
        Assert.Equal(Lanes.NeedsYou, CardFor(pc, "Alpha", "Ada").Lane);
        await Task.Delay(20, Ct);
        switch (how)
        {
            case "closed":
                Say(pc, MessageTypes.DeliverableClosed, MessageTypes.PersonSource, work, """{"team":"Alpha","reason":"not needed any more"}""");
                break;
            case "expired":
                Say(pc, MessageTypes.DeliverableExpired, MessageTypes.HostSource, work, """{"detail":"expired: nothing happened in it for too long"}""");
                break;
            default:
                Say(pc, MessageTypes.DeliverableCompleted, MessageTypes.HostSource, work, """{"delivered":"all of it"}""");
                break;
        }
        await board.ProjectAsync(Ct);
        foreach (var member in new[] { "Ada", "Bea" }) Assert.Equal(Lanes.Done, CardFor(pc, "Alpha", member).Lane);
        return (pc, id, work);
    }

    private static string EndKind(string how) => how switch
    {
        "closed" => "deliverable closed",
        "expired" => "deliverable expired",
        _ => "deliverable done",
    };

    /// <summary>
    /// The team imported by the old app, the board read on from the imported thread. The end message is not in the file
    /// (what the person writes has no team), so the imported card is undone by the replayed reports. Both of the
    /// migrations have run since: the target is put back as it was before them.
    /// </summary>
    private async Task<(Computer Source, Computer Target)> EndedAndReplayed(string how)
    {
        var (source, id, _) = await SourceEndedWhileBlocked(how);
        var target = await NewComputer("ended-target-" + how);
        await target.Engine.ImportTeamAsync(WithoutEnds(Export(source, id)), null, Ct);
        target.Exec("DELETE FROM app_meta WHERE key = 'board.importedMessages';");
        await BoardOf(target).ProjectAsync(Ct);
        return (source, target);
    }

    private static bool InDone(Computer pc, string member) => CardFor(pc, "Alpha", member).Lane == Lanes.Done;

    /// <summary>The imported card is out of Done and no longer says why: its end line is there, with replayed lines after it.</summary>
    private static void AssertUndone(Computer target, string how)
    {
        foreach (var member in new[] { "Ada", "Bea" })
        {
            var card = CardFor(target, "Alpha", member);
            Assert.NotEqual(Lanes.Done, card.Lane);
            Assert.Contains(TrailOf(target, card.Id), t => t.Kind == EndKind(how));
        }
    }

    [Theory]
    [InlineData("closed")]
    [InlineData("completed")]
    [InlineData("expired")]
    public async Task TheEndRepair_PutsBackACardTheEndHadPutInDone_Alone_AfterTheOlderRepairRanLongAgo_AndInOneStartWithIt(string how)
    {
        // Run long ago: 0132 has run on the replayed board, 0134 not yet.
        var (_, target) = await EndedAndReplayed(how);
        if (InDone(target, "Ada") && InDone(target, "Bea"))
        {
            // The replay ended the deliverable again (its end message is in the file): nothing to put back.
            var kept = Everything(target);
            RunMigrations(target, EndRepair);
            Assert.Equal(kept, Everything(target));
            return;
        }
        var ada = CardFor(target, "Alpha", "Ada");
        AssertUndone(target, how);
        RunMigrations(target, Repair);
        AssertUndone(target, how);
        // The older step cannot see it (its list is the cards whose newest move is to Done), and the doubled lines are gone.
        Assert.DoesNotContain(TrailOf(target, ada.Id), t => t.Kind == "moved" && t.Text.StartsWith("Moved to Done"));

        RunMigrations(target, EndRepair);

        foreach (var member in new[] { "Ada", "Bea" })
        {
            var now = CardFor(target, "Alpha", member);
            Assert.True(now.Lane == Lanes.Done && now.Placed && now.Status == "done",
                member + ": " + string.Join("\n", TrailOf(target, now.Id).Select(t => $"{t.At}|{t.Source}|{t.Kind}|{t.Text}")) + "\n" +
                target.Text($"SELECT group_concat(concat_ws('|', id, kind, at, category, done), char(10)) FROM board_timeline WHERE card_id = {now.Id};"));
            var last = TrailOf(target, now.Id)[^1];
            Assert.Equal((BoardProjector.BoardSource, "done"), (last.Source, last.Kind));
            Assert.Contains("deliverable", last.Text);
        }
        var after = Everything(target);
        RunMigrations(target, EndRepair);
        Assert.Equal(after, Everything(target));
    }

    [Theory]
    [InlineData("closed")]
    [InlineData("completed")]
    public async Task TheEndRepair_InOneStartWithTheOlderRepair_PutsTheCardsBack(string how)
    {
        var (_, target) = await EndedAndReplayed(how);
        if (InDone(target, "Ada") && InDone(target, "Bea")) return;
        RunMigrations(target, Repair, EndRepair);
        foreach (var member in new[] { "Ada", "Bea" }) Assert.Equal(Lanes.Done, CardFor(target, "Alpha", member).Lane);
        var after = Everything(target);
        RunMigrations(target, Repair, EndRepair);
        Assert.Equal(after, Everything(target));
    }

    /// <summary>Where the older step has deleted the doubled trail lines, the timeline still shows the replay: lines written after the end's, dated before it.</summary>
    [Fact]
    public async Task TheEndRepair_WhereTheTrailNoLongerShowsTheReplay_TheTimelineDoes()
    {
        var (_, target) = await EndedAndReplayed("closed");
        AssertUndone(target, "closed");
        RunMigrations(target, Repair);
        var ada = CardFor(target, "Alpha", "Ada");
        var end = target.Scalar($"SELECT max(id) FROM board_trail WHERE card_id = {ada.Id} AND kind = 'deliverable closed';");
        Assert.Equal(0, target.Scalar(
            $"SELECT count(*) FROM board_trail r, board_trail e WHERE e.id = {end} AND r.card_id = e.card_id AND r.id > e.id AND julianday(r.at) < julianday(e.at);"));
        Assert.NotEqual(0, target.Scalar(
            $"SELECT count(*) FROM board_timeline d, board_timeline s WHERE d.card_id = {ada.Id} AND d.kind = 'state' AND d.done = 1 AND s.card_id = d.card_id " +
            "AND s.kind = 'state' AND s.id > d.id AND julianday(s.at) < julianday(d.at);"));

        RunMigrations(target, EndRepair);

        Assert.Equal(Lanes.Done, CardFor(target, "Alpha", "Ada").Lane);
        Assert.Equal(Lanes.Done, CardFor(target, "Alpha", "Bea").Lane);
    }

    [Theory]
    [InlineData("closed")]
    [InlineData("completed")]
    public async Task TheEndRepair_LeavesACardThatHadNewWorkAfterTheEnd(string how)
    {
        var (_, target) = await EndedAndReplayed(how);
        if (InDone(target, "Ada") && InDone(target, "Bea")) return;
        var work = target.Scalar("SELECT deliverable FROM board_cards WHERE member = 'Ada';");
        await Task.Delay(20, Ct);
        Told(target, "Alpha", "Ada", work);
        Say(target, MessageTypes.Progress, "Alpha/Bea", work, """{"status":"working again"}""");
        await BoardOf(target).ProjectAsync(Ct);
        var before = new[] { CardFor(target, "Alpha", "Ada"), CardFor(target, "Alpha", "Bea") };

        RunMigrations(target, EndRepair);

        foreach (var was in before)
        {
            var now = CardFor(target, "Alpha", was.Member!);
            Assert.Equal((was.Status, was.Lane), (now.Status, now.Lane));
            Assert.NotEqual(Lanes.Done, now.Lane);
        }
    }

    [Theory]
    [InlineData("closed")]
    [InlineData("completed")]
    public async Task TheEndRepair_LeavesACardTheyMovedByHandAfterTheEnd(string how)
    {
        var (_, target) = await EndedAndReplayed(how);
        if (InDone(target, "Ada") && InDone(target, "Bea")) return;
        await Task.Delay(20, Ct);
        await BoardOf(target).DispatchAsync("board.move", new JsonObject { ["id"] = CardFor(target, "Alpha", "Ada").Id, ["lane"] = Lanes.Todo }, Ct);
        var before = Everything(target);
        var bea = CardFor(target, "Alpha", "Bea");

        RunMigrations(target, EndRepair);

        var ada = CardFor(target, "Alpha", "Ada");
        Assert.Equal(Lanes.Todo, ada.Lane);
        Assert.Equal(Lanes.Done, CardFor(target, "Alpha", "Bea").Lane);
        // Only the other card changed.
        Assert.NotEqual(before, Everything(target));
        Assert.NotEqual(Lanes.Done, bea.Lane);
    }

    [Fact]
    public async Task TheEndRepair_LeavesACardTheEndNeverPutInDone_OneNeverReplayed_AndOneAlreadyInDone()
    {
        // Never replayed: the source board as it stands (both cards in Done after the end).
        var (source, _, _) = await SourceEndedWhileBlocked("closed");
        var before = Everything(source);
        RunMigrations(source, EndRepair);
        Assert.Equal(before, Everything(source));

        // Never in Done: a card of an imported team that no deliverable ended, with a report written out of order.
        var (_, target) = await EndedAndReplayed("closed");
        var ada = CardFor(target, "Alpha", "Ada");
        target.Exec($"DELETE FROM board_trail WHERE card_id = {ada.Id} AND kind = 'deliverable closed';");
        var kept = TrailOf(target, ada.Id);
        var lane = CardFor(target, "Alpha", "Ada").Lane;
        RunMigrations(target, EndRepair);
        Assert.Equal(kept, TrailOf(target, ada.Id));
        Assert.Equal(lane, CardFor(target, "Alpha", "Ada").Lane);
        Assert.NotEqual(Lanes.Done, lane);
        // The other card, with its end line, is put back.
        Assert.Equal(Lanes.Done, CardFor(target, "Alpha", "Bea").Lane);
    }

    /// <summary>A card the deliverable's completion left out of Done on purpose has no end line: it stays, replayed or not.</summary>
    [Fact]
    public async Task TheEndRepair_LeavesACardLeftOutOfDoneWhenTheDeliverableCompleted()
    {
        var (source, id) = await SourceWithMovedCards();
        var target = await NewComputer("left-out-target");
        await target.Engine.ImportTeamAsync(Export(source, id), null, Ct);
        target.Exec("DELETE FROM app_meta WHERE key = 'board.importedMessages';");
        await BoardOf(target).ProjectAsync(Ct);
        RunMigrations(target, Repair);
        var tess = CardFor(target, "Alpha", "TesterTess");
        Assert.NotEqual(Lanes.Done, tess.Lane);
        var kept = TrailOf(target, tess.Id);

        RunMigrations(target, EndRepair);

        Assert.Equal(tess.Lane, CardFor(target, "Alpha", "TesterTess").Lane);
        Assert.Equal(kept, TrailOf(target, tess.Id));
    }

    /// <summary>A card whose timeline is still to be rebuilt has no timeline lines to read: only its trail can prove the replay.</summary>
    [Fact]
    public async Task TheEndRepair_ACardWithATimelineToRebuild_IsPutBackFromItsTrailAndGetsNoWasDoneLine()
    {
        var (_, target) = await EndedAndReplayed("closed");
        var ada = CardFor(target, "Alpha", "Ada");
        target.Exec($"UPDATE board_cards SET timeline_rebuild = 1 WHERE id = {ada.Id};");
        target.Exec($"DELETE FROM board_timeline WHERE card_id = {ada.Id};");
        var lines = target.Scalar("SELECT count(*) FROM board_timeline;");
        var others = target.Scalar($"SELECT count(*) FROM board_timeline WHERE card_id <> {ada.Id};");

        RunMigrations(target, EndRepair);

        Assert.Equal(Lanes.Done, CardFor(target, "Alpha", "Ada").Lane);
        Assert.Equal(0, target.Scalar($"SELECT count(*) FROM board_timeline WHERE card_id = {ada.Id};"));
        Assert.True(lines >= others);
    }
}
