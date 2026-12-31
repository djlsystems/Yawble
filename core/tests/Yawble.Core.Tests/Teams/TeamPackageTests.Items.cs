using System.Text.Json.Nodes;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Storage;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>Cards and deliverables name a backlog item by its label, which a computer of its own already uses for another item.</summary>
public partial class TeamPackageTests
{
    private static BoardStore ItemsOn(Computer pc) => new(pc.Db.ConnectionString);

    /// <summary>A dispatch of the item as the board makes one: the message with its label, the history row and the item's own pointer.</summary>
    private static long Dispatch(Computer pc, string team, long item)
    {
        var store = ItemsOn(pc);
        var row = store.Item(item)!;
        var work = Say(pc, MessageTypes.InstructionPrefix + team + "/Manager", MessageTypes.PersonSource, null,
            new JsonObject { ["text"] = "Backlog item " + row.Label + " is dispatched to your team.", ["item"] = row.Label }.ToJsonString());
        store.AddDispatch(item, team, work, "you");
        store.SaveItem(row with { Team = team, DispatchedTeam = team, DispatchedDeliverable = work, DispatchedAt = store.Now() });
        return work;
    }

    private static void CardNaming(Computer pc, string team, string title, string? item, long work) =>
        ItemsOn(pc).AddCard(team, "Ada", item, title, "", "done", Lanes.Done, work);

    private static void Complete(Computer pc, string team, long work) => Say(pc, MessageTypes.DeliverableCompleted, team + "/Manager", work, """{"delivered":"all of it"}""");

    private static string? ItemOfCard(Computer pc, string title) => pc.Text("SELECT item FROM board_cards WHERE title = $t;", ("$t", title));

    private static async Task<Dictionary<long, string?>> PageItems(Computer pc)
    {
        pc.Engine.Board = BoardOf(pc);
        var page = await pc.Engine.DeliverablesPageAsync(null, null, "all", 100, Ct);
        return page.Rows.ToDictionary(r => r.Summary.Id, r => r.Item?.Label);
    }

    private static IReadOnlyDictionary<long, BoardStore.ItemWork> Work(Computer pc) => ItemsOn(pc).WorkOfItems([.. ItemsOn(pc).Items(), .. ItemsOn(pc).Items(archived: true)]);

    /// <summary>
    /// Team Alpha with B001, dispatched twice (both completed), B002, archived after its dispatch, and B003, which no team
    /// has and so is not in the file. A card of each, one with its label written another way.
    /// </summary>
    private async Task<(Computer Source, long TeamId)> SourceWithItems(string name = "items-source", string team = "Alpha")
    {
        var pc = await NewComputer(name);
        var id = await pc.Engine.CreateTeamAsync(team, ct: Ct);
        await pc.Engine.AddMemberAsync(team, "Ada", ct: Ct);
        await pc.Engine.DrainTeamAsync(team, Ct);
        var store = ItemsOn(pc);
        var live = store.AddItem(team + " live", "", team);
        var old = store.AddItem(team + " archived", "", team);
        var theirs = store.AddItem(team + " nobody's", "", null);
        var first = Dispatch(pc, team, live.Id);
        CardNaming(pc, team, team + " first", live.Label, first);
        Complete(pc, team, first);
        var again = Dispatch(pc, team, live.Id);
        CardNaming(pc, team, team + " again", "b0001", again);
        CardNaming(pc, team, team + " not carried", theirs.Label, again);
        CardNaming(pc, team, team + " unknown", "B050", again);
        Complete(pc, team, again);
        var gone = Dispatch(pc, team, old.Id);
        CardNaming(pc, team, team + " gone", old.Label, gone);
        Complete(pc, team, gone);
        store.SaveItem(store.Item(old.Id)! with { ArchivedAt = store.Now() });
        return (pc, id);
    }

    private async Task<Computer> TargetWithItems(int items = 3, string name = "target")
    {
        var target = await NewComputer(name);
        for (var i = 1; i <= items; i++) ItemsOn(target).AddItem("own " + i, "", null);
        return target;
    }

    private static long ItemId(Computer pc, string title) => pc.Scalar("SELECT id FROM backlog_items WHERE title = $t;", ("$t", title));

    private static long WorkOf(Computer pc, string card) => pc.Scalar("SELECT deliverable FROM board_cards WHERE title = $t;", ("$t", card));

    [Fact]
    public async Task AnImport_GivesItsCardsAndDeliverablesTheImportedItemsNumbers_NeverThoseOfItemsHere()
    {
        var (source, id) = await SourceWithItems();
        var file = Export(source, id);
        var target = await TargetWithItems();

        await target.Engine.ImportTeamAsync(file, null, Ct);

        var live = ItemsOn(target).Item(ItemId(target, "Alpha live"))!;
        var old = ItemsOn(target).Item(ItemId(target, "Alpha archived"))!;
        Assert.Equal((4L, 5L), (live.Id, old.Id));
        Assert.Equal((live.Label, live.Label, old.Label),
            (ItemOfCard(target, "Alpha first"), ItemOfCard(target, "Alpha again"), ItemOfCard(target, "Alpha gone")));
        Assert.Null(ItemOfCard(target, "Alpha not carried"));
        Assert.Null(ItemOfCard(target, "Alpha unknown"));

        var work = Work(target);
        foreach (var own in new[] { 1L, 2L, 3L }) Assert.Empty(work[own].Involved);
        Assert.Equal([WorkOf(target, "Alpha first"), WorkOf(target, "Alpha again")], work[live.Id].Involved.Select(d => d.Deliverable));
        Assert.Equal(WorkOf(target, "Alpha again"), work[live.Id].CompletedDeliverable);
        Assert.Equal(WorkOf(target, "Alpha gone"), work[old.Id].CompletedDeliverable);

        var page = await PageItems(target);
        Assert.Equal(live.Label, page[WorkOf(target, "Alpha first")]);
        Assert.Equal(live.Label, page[WorkOf(target, "Alpha again")]);
        Assert.Equal(old.Label, page[WorkOf(target, "Alpha gone")]);
    }

    [Fact]
    public async Task AnImportedDeliverableWithNoCardOrPointer_ShowsNoItem_NotTheOneHereWithItsOldNumber()
    {
        var (source, id) = await SourceWithItems();
        source.Exec("DELETE FROM board_cards WHERE title = 'Alpha first';");
        var file = Export(source, id);
        var target = await TargetWithItems();

        await target.Engine.ImportTeamAsync(file, null, Ct);

        var first = target.Scalar("SELECT min(correlation_id) FROM messages;");
        Assert.Null((await PageItems(target))[first]);
    }

    [Fact]
    public async Task TwoImportsOneAfterTheOther_EachKeepTheirOwnItems()
    {
        var (source, id) = await SourceWithItems();
        var (other, otherId) = await SourceWithItems("items-other", "Beta");
        var target = await TargetWithItems();

        await target.Engine.ImportTeamAsync(Export(source, id), null, Ct);
        await target.Engine.ImportTeamAsync(Export(other, otherId, "beta.yawble-team"), null, Ct);

        foreach (var team in new[] { "Alpha", "Beta" })
        {
            var live = BoardStore.Label(ItemId(target, team + " live"));
            Assert.Equal(live, ItemOfCard(target, team + " first"));
            Assert.Equal(live, ItemOfCard(target, team + " again"));
            Assert.Equal(BoardStore.Label(ItemId(target, team + " archived")), ItemOfCard(target, team + " gone"));
        }
        foreach (var own in new[] { 1L, 2L, 3L }) Assert.Empty(Work(target)[own].Involved);
    }

    private const string ItemRepair = "0133_imported_card_items";

    private static void RunItemRepair(Computer pc)
    {
        // 0133 makes the two tables of the list: they go first, so the step runs as it did when the team was imported before it.
        pc.Exec("DROP TABLE IF EXISTS backlog_text_numbers;");
        pc.Exec("DROP TABLE IF EXISTS backlog_item_origins;");
        pc.Exec("DELETE FROM schema_migrations WHERE name = $n;", ("$n", ItemRepair));
        SchemaMigrator.Migrate(pc.Db.ConnectionString);
    }

    private static string CardItems(Computer pc) => pc.Text(
        "SELECT group_concat(title || '=' || coalesce(item, '-'), char(10)) FROM (SELECT * FROM board_cards ORDER BY id);")!;

    /// <summary>A team imported before the fix: every card kept the label it had on the source.</summary>
    private async Task<Computer> ImportedWithOldLabels()
    {
        var (source, id) = await SourceWithItems();
        var target = await TargetWithItems();
        await target.Engine.ImportTeamAsync(Export(source, id), null, Ct);
        foreach (var (title, item) in new[] { ("first", "B001"), ("again", "b0001"), ("not carried", "B003"), ("unknown", "B050"), ("gone", "B002") })
            target.Exec("UPDATE board_cards SET item = $i WHERE title = $t;", ("$i", item), ("$t", "Alpha " + title));
        return target;
    }

    [Fact]
    public async Task TheItemRepair_GivesImportedCardsTheNewNumber_AndLeavesCardsMadeSinceOrWithoutProof()
    {
        var target = await ImportedWithOldLabels();
        var live = BoardStore.Label(ItemId(target, "Alpha live"));
        var old = BoardStore.Label(ItemId(target, "Alpha archived"));
        // Made here after the import: with the new number, and in a dispatch of an item here that has an old number.
        CardNaming(target, "Alpha", "since", live, WorkOf(target, "Alpha again"));
        var own = Dispatch(target, "Alpha", 1);
        CardNaming(target, "Alpha", "own", "B001", own);

        RunItemRepair(target);

        // The first dispatch has no pointer left: the number every item moved by says what it was.
        Assert.Equal((live, live, old), (ItemOfCard(target, "Alpha first"), ItemOfCard(target, "Alpha again"), ItemOfCard(target, "Alpha gone")));
        Assert.Equal((live, "B001"), (ItemOfCard(target, "since"), ItemOfCard(target, "own")));
        // Not carried or unknown: nothing says which item was meant, so the rows stay.
        Assert.Equal(("B003", "B050"), (ItemOfCard(target, "Alpha not carried"), ItemOfCard(target, "Alpha unknown")));

        var after = CardItems(target);
        RunItemRepair(target);
        Assert.Equal(after, CardItems(target));
    }

    [Fact]
    public async Task TheItemRepair_ChangesNothingWithoutProof()
    {
        var target = await ImportedWithOldLabels();
        target.Exec("UPDATE backlog_items SET dispatched_deliverable = NULL;");
        var before = CardItems(target);

        RunItemRepair(target);

        Assert.Equal(before, CardItems(target));
    }

    [Fact]
    public async Task TheItemRepair_DoesNotTouchATeamThatWasNeverImported()
    {
        var (source, _) = await SourceWithItems();
        // A dispatch from before the history rows, of an item dispatched again since.
        source.Exec("DELETE FROM backlog_dispatches WHERE id = (SELECT min(id) FROM backlog_dispatches);");
        var before = CardItems(source);

        RunItemRepair(source);

        Assert.Equal(before, CardItems(source));
    }
}

