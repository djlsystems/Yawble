using Yawble.Core.Board;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>A team exported again after an import, a file with rows that cannot be trusted, and an item that moved to another team.</summary>
public partial class TeamPackageTests
{
    private static string Marked(Computer pc) => pc.Text(
        "SELECT group_concat(s, ' ') FROM (SELECT i.title || ':' || n.was_number || 'x' || n.times || ':' || n.import_uid AS s FROM backlog_text_numbers n "
        + "JOIN backlog_items i ON i.id = n.item_id ORDER BY i.id, n.was_number);") ?? "";

    /// <summary>The team imported once (items at 4 and 5, marks for 1 and 2 under one uid), and its file made again.</summary>
    private async Task<(Computer Middle, long TeamId, string Uid)> ImportedOnce()
    {
        var (source, id) = await SourceWithNumbers();
        var middle = await TargetWithItems();
        var first = await middle.Engine.ImportTeamAsync(Export(source, id), null, Ct);
        return (middle, first.TeamId, middle.Text("SELECT import_uid FROM backlog_item_origins LIMIT 1;")!);
    }

    [Fact]
    public async Task AnImportedTeamExportedAndImportedAgain_KeepsTheEarlierRowsAndMarksBesideTheNewOnes()
    {
        var (middle, team, uid) = await ImportedOnce();
        var last = await TargetWithItems(2, "last");

        await last.Engine.ImportTeamAsync(Export(middle, team, "again.yawble-team"), null, Ct);

        var first = ItemId(last, "Alpha first");
        // Each item has the number of the file it came from now (4, 5) and the one before (1, 2), the older with its own uid.
        Assert.Equal("Alpha first=1:import Alpha second B001=2:import Alpha first=4:import Alpha second B001=5:import", Origins(last));
        Assert.Equal(2, last.Scalar("SELECT count(DISTINCT import_uid) FROM backlog_item_origins;"));
        Assert.Equal(uid, last.Text("SELECT import_uid FROM backlog_item_origins WHERE was_number = 1 AND item_id = $i;", ("$i", first)));
        Assert.Equal(4, last.Scalar("SELECT count(*) FROM backlog_item_origins WHERE imported_at IS NOT NULL AND source_team IS NOT NULL;"));
        // The numbers marked at the first import are not ids of the second file, and keep their mark and uid all the same.
        Assert.Equal($"Alpha first:1x2:{uid} Alpha first:2x2:{uid} Alpha second B001:1x1:{uid}", Marked(last));
    }

    [Fact]
    public async Task AMarkTheTextNoLongerAgreesWith_IsLost_UnlessTheNumberIsAnIdOfTheFile_ThenItIsNewWithTheNewUid()
    {
        var (middle, team, uid) = await ImportedOnce();
        var other = new string('b', 32);
        // Edited here without the app's rule (a number stands more often, or less, or not at all). Items 4 and 5 are the file's ids.
        middle.Exec("UPDATE backlog_items SET body = 'B001 B001 B001 B002 B005 B005' WHERE title = 'Alpha first';");
        middle.Exec("INSERT INTO backlog_text_numbers (item_id, team_id, was_number, import_uid, times) SELECT id, team_id, 5, $u, 1 FROM backlog_items WHERE title = 'Alpha first';", ("$u", other));
        middle.Exec("UPDATE backlog_items SET title = 'Alpha second' WHERE title = 'Alpha second B001';");
        var last = await TargetWithItems(2, "last");

        await last.Engine.ImportTeamAsync(Export(middle, team, "again.yawble-team"), null, Ct);

        var text = Marked(last);
        // B001 stands 3 times against a mark of 2: lost (not an id of the file). B002 once against 2: kept with the earlier uid, once.
        // B005 twice against a mark of 1, and 5 is an id of the file: an ordinary new number with a new uid.
        Assert.Contains($"Alpha first:2x1:{uid}", text);
        Assert.DoesNotContain("Alpha first:1x", text);
        Assert.DoesNotContain($"{other}", text);
        var fresh = last.Text("SELECT import_uid FROM backlog_text_numbers WHERE was_number = 5;");
        Assert.True(IsUid(fresh));
        Assert.NotEqual(uid, fresh);
        Assert.NotEqual(other, fresh);
        Assert.Equal(1, last.Scalar("SELECT count(*) FROM backlog_text_numbers WHERE was_number = 5 AND times = 2;"));
        // The second item's title no longer names B001: its mark is gone.
        Assert.DoesNotContain("Alpha second", text);
    }

    [Fact]
    public async Task ADerivedItem_GetsNoNewMark_ButKeepsTheValidEarlierOnes()
    {
        var (middle, team, uid) = await ImportedOnce();
        middle.Exec("INSERT INTO backlog_item_origins (item_id, team_id, was_number, import_uid, how) SELECT id, team_id, 77, $u, 'derived' FROM backlog_items WHERE title = 'Alpha first';", ("$u", new string('d', 32)));
        middle.Exec("UPDATE backlog_items SET body = 'B001 and B005' WHERE title = 'Alpha first';");
        var last = await TargetWithItems(2, "last");

        await last.Engine.ImportTeamAsync(Export(middle, team, "again.yawble-team"), null, Ct);

        // B005 is an id of the file but this item came by a proof only: no mark. B001 was marked earlier and still stands: kept.
        Assert.Equal($"Alpha first:1x1:{uid} Alpha second B001:1x1:{uid}", Marked(last));
        Assert.Equal(1, last.Scalar("SELECT count(*) FROM backlog_item_origins WHERE was_number = 77 AND how = 'derived';"));
    }

    /// <summary>The two tables of a computer made lax, so a file can be made with rows the app itself never writes.</summary>
    private static void LaxTables(Computer pc)
    {
        pc.Exec("DROP TABLE backlog_item_origins;");
        pc.Exec("DROP TABLE backlog_text_numbers;");
        pc.Exec("CREATE TABLE backlog_item_origins (id INTEGER PRIMARY KEY AUTOINCREMENT, item_id, team_id, was_number, import_uid, source_team, imported_at, how);");
        pc.Exec("CREATE TABLE backlog_text_numbers (id INTEGER PRIMARY KEY AUTOINCREMENT, item_id, team_id, was_number, import_uid, times);");
    }

    private static void FileRow(Computer pc, object? item, object? team, object? was, object? uid, object? source, object? at, object? how) =>
        pc.Exec("INSERT INTO backlog_item_origins (item_id, team_id, was_number, import_uid, source_team, imported_at, how) VALUES ($i, $t, $w, $u, $s, $a, $h);",
            ("$i", item), ("$t", team), ("$w", was), ("$u", uid), ("$s", source), ("$a", at), ("$h", how));

    [Fact]
    public async Task ARowOfAFileThatCannotBeTrusted_IsLeftOut_AndTheImportGoesOn()
    {
        var (source, id) = await SourceWithNumbers();
        LaxTables(source);
        var first = ItemId(source, "Alpha first");
        var u = (char c) => new string(c, 32);
        var guid = Guid.NewGuid().ToString("D");
        FileRow(source, first, 777L, 7L, u('1'), null, null, "import");                                // good, and its team_id is not read
        FileRow(source, first, id, 8L, u('1'), null, null, "import");                                    // the same (item, uid)
        FileRow(source, first, id, 7L, u('2'), null, null, "import");                                    // the same (item, number)
        FileRow(source, first, id, 9L, u('3'), guid, "2026-12-01T10:00:00.0000000+00:00", "import");    // good, with a time and a source
        FileRow(source, first, id, 0L, u('4'), null, null, "import");                                    // not above 0
        FileRow(source, first, id, -3L, u('4'), null, null, "import");
        FileRow(source, first, id, "ten", u('4'), null, null, "import");                                 // not a number
        FileRow(source, first, id, 10L, "ABCDEFABCDEFABCDEFABCDEFABCDEFAB", null, null, "import");       // upper case
        FileRow(source, first, id, 11L, "abc", null, null, "import");                                    // not 32 digits
        FileRow(source, first, id, 12L, 12345L, null, null, "import");                                   // not text
        FileRow(source, first, id, 13L, u('5'), null, null, "other");                                    // not one of the two values
        FileRow(source, first, id, 14L, u('6'), null, "yesterday", "import");                            // not a time
        FileRow(source, first, id, 15L, u('7'), "not-a-guid", null, "import");                           // not a guid
        FileRow(source, 4242L, id, 16L, u('8'), null, null, "import");                                   // an item not in the file
        FileRow(source, null, id, 17L, u('9'), null, null, "import");                                    // an item that was deleted
        FileRow(source, "x", id, 18L, u('9'), null, null, "import");                                     // not an id
        source.Exec("INSERT INTO backlog_text_numbers (item_id, team_id, was_number, import_uid, times) VALUES ($i, 5, 2, $u, 'many');", ("$i", first), ("$u", u('1')));
        source.Exec("INSERT INTO backlog_text_numbers (item_id, team_id, was_number, import_uid, times) VALUES ($i, 5, 1, $u, 0);", ("$i", first), ("$u", u('1')));
        source.Exec("INSERT INTO backlog_text_numbers (item_id, team_id, was_number, import_uid, times) VALUES (4242, 5, 1, $u, 1);", ("$u", u('1')));
        var target = await TargetWithItems();

        var imported = await target.Engine.ImportTeamAsync(Export(source, id), null, Ct);

        // Which of two clashing rows stays follows the order the file holds them in; one of them does, and none of the bad ones.
        var kept = target.Text("SELECT group_concat(was_number, ',') FROM (SELECT was_number FROM backlog_item_origins WHERE item_id = $i ORDER BY was_number);", ("$i", ItemId(target, "Alpha first")));
        Assert.Contains(kept, new[] { "1,7,9", "1,7,8,9", "1,8,9" });
        Assert.Contains("9", kept!.Split(','));
        Assert.Equal(0, target.Scalar("SELECT count(*) FROM (SELECT 1 FROM backlog_item_origins GROUP BY item_id, was_number HAVING count(*) > 1);"));
        Assert.Equal(0, target.Scalar("SELECT count(*) FROM (SELECT 1 FROM backlog_item_origins GROUP BY item_id, import_uid HAVING count(*) > 1);"));
        Assert.Equal(0, target.Scalar("SELECT count(*) FROM backlog_item_origins WHERE item_id = (SELECT id FROM backlog_items WHERE title = 'Alpha first') AND (was_number > 9 OR (was_number > 1 AND was_number < 7));"));
        Assert.Equal(0, target.Scalar("SELECT count(*) FROM backlog_item_origins WHERE team_id <> $t;", ("$t", imported.TeamId)));
        Assert.Equal(0, target.Scalar("SELECT count(*) FROM backlog_item_origins WHERE item_id IS NULL OR item_id NOT IN (SELECT id FROM backlog_items);"));
        Assert.Equal("2026-12-01T10:00:00.0000000+00:00", target.Text("SELECT imported_at FROM backlog_item_origins WHERE was_number = 9;"));
        Assert.Equal(guid, target.Text("SELECT source_team FROM backlog_item_origins WHERE was_number = 9;"));
        Assert.Equal("import", target.Text("SELECT how FROM backlog_item_origins WHERE was_number = 9;"));
        // The marks of the file say nothing: the numbers are found in the text, and are marked as for any file.
        Assert.Equal("Alpha first:1x2 Alpha first:2x2 Alpha second B001:1x1", Marks(target));
        Assert.Equal(1, target.Scalar("SELECT count(DISTINCT import_uid) FROM backlog_text_numbers;"));
    }

    // ------------------------------------------------------------------ a file from an app that kept no list, of a team imported there

    /// <summary>
    /// The team imported into a computer with one item of its own (its items are 2 and 3 there, 1 and 2 on the first computer), by an app
    /// that did not renumber its cards: the cards still say the first computer's numbers. Its file is returned.
    /// </summary>
    private async Task<(string File, Computer Third)> FileOfAnOldImport(bool proof, bool besideZero = false, bool madeLater = false)
    {
        var (source, id) = await SourceWithItems();
        var middle = await TargetWithItems(1, "middle");
        var imported = await middle.Engine.ImportTeamAsync(Export(source, id), null, Ct);
        // Made on the middle computer after the import: it names the item by its id there.
        CardNaming(middle, "Alpha", "Alpha since", BoardStore.Label(ItemId(middle, "Alpha live")), WorkOf(middle, "Alpha again"));
        foreach (var (title, item) in new[] { ("first", "B001"), ("again", "b0001"), ("not carried", "B003"), ("unknown", "B050"), ("gone", "B002") })
            middle.Exec("UPDATE board_cards SET item = $i WHERE title = $t;", ("$i", item), ("$t", "Alpha " + title));
        // A dispatch that began on the file's computer: its number is its item's id (the item archived is 3 there, 2 here).
        if (besideZero)
        {
            middle.Exec("UPDATE messages SET payload = json_set(payload, '$.item', 'B003') WHERE seq = $d;", ("$d", WorkOf(middle, "Alpha gone")));
            middle.Exec("UPDATE board_cards SET item = 'B003' WHERE title = 'Alpha gone';");
        }
        // An item made here after the import (id 4) and dispatched, a card naming it, the item deleted since; another item has the next id (5).
        if (madeLater)
        {
            var later = ItemsOn(middle).AddItem("Alpha made later", "", "Alpha", BacklogTypes.Other);
            ItemsOn(middle).AddItem("Alpha bystander", "", "Alpha", BacklogTypes.Other);
            CardNaming(middle, "Alpha", "Alpha later", BoardStore.Label(later.Id), Dispatch(middle, "Alpha", later.Id));
            ItemsOn(middle).SaveItem(ItemsOn(middle).Item(later.Id)! with { ArchivedAt = ItemsOn(middle).Now() });
            Assert.True(ItemsOn(middle).DeleteItem(later.Id));
        }
        // What the app before the list left: no rows of it, and the items' texts name the first computer's numbers.
        middle.Exec("DELETE FROM backlog_item_origins;");
        middle.Exec("DELETE FROM backlog_text_numbers;");
        middle.Exec("UPDATE backlog_items SET body = 'see B001 and B002' WHERE title = 'Alpha live';");
        // Proofs that disagree: one dispatch's message names an item that puts the offset somewhere else.
        if (!proof) middle.Exec("UPDATE messages SET payload = json_set(payload, '$.item', 'B001') WHERE seq = $d;", ("$d", WorkOf(middle, "Alpha gone")));
        // The file of the app before the list: 0133 is not in its migrations.
        return (WithoutMigration(Export(middle, imported.TeamId, "old-import.yawble-team"), ItemRepair), await TargetWithItems(3, "third"));
    }

    private static string WithoutMigration(string file, string name)
    {
        var changed = file + "." + Guid.NewGuid().ToString("N");
        File.Copy(file, changed);
        using var zip = System.IO.Compression.ZipFile.Open(changed, System.IO.Compression.ZipArchiveMode.Update);
        var entry = zip.GetEntry("manifest.json")!;
        string text;
        using (var r = new StreamReader(entry.Open())) text = r.ReadToEnd();
        var manifest = System.Text.Json.Nodes.JsonNode.Parse(text)!.AsObject();
        var list = (System.Text.Json.Nodes.JsonArray)manifest["schema"]!["migrations"]!;
        foreach (var n in list.Where(n => n!.GetValue<string>() == name).ToList()) list.Remove(n);
        entry.Delete();
        using var w = new StreamWriter(zip.CreateEntry("manifest.json").Open(), new System.Text.UTF8Encoding(false));
        w.Write(manifest.ToJsonString());
        return changed;
    }

    /// <summary>The cards of the team Alpha that name an item on the computer: each names the item it was dispatched for.</summary>
    private static void AssertCardsNameTheirItems(Computer pc, params string[] more)
    {
        var live = BoardStore.Label(ItemId(pc, "Alpha live"));
        var archived = BoardStore.Label(ItemId(pc, "Alpha archived"));
        Assert.Equal((live, live, archived), (ItemOfCard(pc, "Alpha first"), ItemOfCard(pc, "Alpha again"), ItemOfCard(pc, "Alpha gone")));
        foreach (var card in more) Assert.Equal(live, ItemOfCard(pc, card));
    }

    /// <summary>The team imported (by this app), exported and imported again: the file's messages keep the first computer's number for good.</summary>
    private async Task<(Computer Middle, long TeamId)> ImportedByThisApp()
    {
        var (source, id) = await SourceWithItems();
        source.Exec("UPDATE backlog_items SET body = 'see B001' WHERE title = 'Alpha live';");
        var middle = await TargetWithItems(1, "middle");
        var imported = await middle.Engine.ImportTeamAsync(Export(source, id), null, Ct);
        AssertCardsNameTheirItems(middle);
        return (middle, imported.TeamId);
    }

    [Fact]
    public async Task ATeamImportedByThisApp_ExportedAndImportedAgain_KeepsEveryCardsItem_AndMarksTheItems()
    {
        var (middle, team) = await ImportedByThisApp();
        var third = await TargetWithItems(3, "third");

        await third.Engine.ImportTeamAsync(Export(middle, team, "again.yawble-team"), null, Ct);

        AssertCardsNameTheirItems(third);
        Assert.Equal("1,2", third.Text("SELECT group_concat(was_number) FROM (SELECT was_number FROM backlog_item_origins WHERE item_id = $i ORDER BY was_number);", ("$i", ItemId(third, "Alpha live"))));
        Assert.Equal("2,3", third.Text("SELECT group_concat(was_number) FROM (SELECT was_number FROM backlog_item_origins WHERE item_id = $i ORDER BY was_number);", ("$i", ItemId(third, "Alpha archived"))));
        Assert.Equal(1, third.Scalar("SELECT count(*) FROM backlog_text_numbers n JOIN backlog_items i ON i.id = n.item_id WHERE i.title = 'Alpha live' AND n.was_number = 1;"));
        Assert.Equal(0, third.Scalar("SELECT count(*) FROM backlog_item_origins WHERE how = 'derived';"));
    }

    [Fact]
    public async Task ATeamPutRightByTheRepair_ExportedAndImportedAgain_KeepsEveryCardsItem()
    {
        var target = await ImportedWithOldLabels();
        RunItemRepair(target);
        var third = await TargetWithItems(3, "third");

        await third.Engine.ImportTeamAsync(Export(target, target.Scalar("SELECT id FROM teams WHERE name = 'Alpha';"), "repaired.yawble-team"), null, Ct);

        AssertCardsNameTheirItems(third);
        // The rows the repair worked out on the middle computer travel with the new ones.
        Assert.Equal("Alpha live=1:derived Alpha archived=2:derived Alpha live=4:import Alpha archived=5:import", Origins(third));
    }

    [Fact]
    public async Task ADispatchMadeOnTheMiddleComputerAfterTheImport_KeepsItsCard_AndTheOthersToo()
    {
        var (middle, team) = await ImportedByThisApp();
        var work = Dispatch(middle, "Alpha", ItemId(middle, "Alpha live"));
        CardNaming(middle, "Alpha", "Alpha new", BoardStore.Label(ItemId(middle, "Alpha live")), work);
        var third = await TargetWithItems(3, "third");

        await third.Engine.ImportTeamAsync(Export(middle, team, "again.yawble-team"), null, Ct);

        AssertCardsNameTheirItems(third, "Alpha new");
    }

    [Fact]
    public async Task AFileOfAnOldImportWithAnOffsetBesideADistanceOfZero_GivesItemsOnlyWhereTheProofIs()
    {
        var (file, third) = await FileOfAnOldImport(proof: true, besideZero: true);

        await third.Engine.ImportTeamAsync(file, null, Ct);

        var live = BoardStore.Label(ItemId(third, "Alpha live"));
        // Offset 1 proven by "again"; "gone" began on the file's computer (its number is its id there); "first" has no proof beside a 0.
        Assert.Equal((live, live, BoardStore.Label(ItemId(third, "Alpha archived"))), (ItemOfCard(third, "Alpha again"), ItemOfCard(third, "Alpha since"), ItemOfCard(third, "Alpha gone")));
        Assert.Null(ItemOfCard(third, "Alpha first"));
        Assert.Null(ItemOfCard(third, "Alpha not carried"));
        Assert.Null(ItemOfCard(third, "Alpha unknown"));
        Assert.Equal("", Marks(third));
        Assert.Equal("Alpha live=1:derived Alpha live=2:import Alpha archived=3:import", Origins(third));
    }

    [Fact]
    public async Task ACardOfAFileThatNamesTheFirstComputersNumber_GetsTheItemTheProofGives_NotAnotherOne()
    {
        var (file, third) = await FileOfAnOldImport(proof: true);

        await third.Engine.ImportTeamAsync(file, null, Ct);

        var live = BoardStore.Label(ItemId(third, "Alpha live"));
        var archived = BoardStore.Label(ItemId(third, "Alpha archived"));
        // "first" has no proof of its own: it names no item, which is better than a wrong one.
        Assert.Null(ItemOfCard(third, "Alpha first"));
        Assert.Equal((live, archived), (ItemOfCard(third, "Alpha again"), ItemOfCard(third, "Alpha gone")));
        // A card of such a deliverable that names another number: where it was made is not known.
        Assert.Null(ItemOfCard(third, "Alpha not carried"));
        Assert.Null(ItemOfCard(third, "Alpha unknown"));
        // A card made on the middle computer names its item by the id there.
        Assert.Equal(live, ItemOfCard(third, "Alpha since"));
        // No new mark (the text names the first computer's numbers); the first computer's number of each item is saved as worked out.
        Assert.Equal("", Marks(third));
        Assert.Equal("Alpha live=1:derived Alpha live=2:import Alpha archived=2:derived Alpha archived=3:import", Origins(third));
    }

    [Fact]
    public async Task ACardOfADeliverableBegunOnTheMiddleComputerWithItsItemDeleted_NamesNoItem_NotTheOneAtNumberPlusOffset()
    {
        var (file, third) = await FileOfAnOldImport(proof: true, madeLater: true);

        await third.Engine.ImportTeamAsync(file, null, Ct);

        Assert.Null(ItemOfCard(third, "Alpha later"));
        Assert.Equal(1, third.Scalar("SELECT count(*) FROM backlog_items WHERE title = 'Alpha bystander';"));
    }

    [Fact]
    public async Task ACardOfAFileWhoseProofsContradict_NamesNoItem_AndNothingIsMarked()
    {
        var (file, third) = await FileOfAnOldImport(proof: false);

        await third.Engine.ImportTeamAsync(file, null, Ct);

        foreach (var card in new[] { "first", "again", "gone", "not carried", "unknown" }) Assert.Null(ItemOfCard(third, "Alpha " + card));
        Assert.Equal("", Marks(third));
        Assert.Equal("Alpha live=2:import Alpha archived=3:import", Origins(third));
    }

    [Fact]
    public async Task ADeletedTeam_LeavesItsItemsAndSoTheirRows()
    {
        var (middle, team, _) = await ImportedOnce();
        var items = middle.Scalar("SELECT count(*) FROM backlog_items;");
        var origins = middle.Scalar("SELECT count(*) FROM backlog_item_origins;");
        var marks = middle.Scalar("SELECT count(*) FROM backlog_text_numbers;");

        await middle.Engine.DeleteTeamAsync("Alpha", Ct);

        // The team's items stay on the computer (nothing deletes them with the team), so do the rows that point at them.
        Assert.Equal((items, origins, marks), (middle.Scalar("SELECT count(*) FROM backlog_items;"), middle.Scalar("SELECT count(*) FROM backlog_item_origins;"),
            middle.Scalar("SELECT count(*) FROM backlog_text_numbers;")));
        Assert.Equal(0, middle.Scalar("SELECT count(*) FROM pragma_foreign_key_check;"));
    }

    // ------------------------------------------------------------------ an item moved to another team after its import

    [Fact]
    public async Task AnItemMovedToAnotherTeamAfterItsImport_BreaksNeitherTheExportNorTheImport_OfEitherTeam()
    {
        var (middle, team, _) = await ImportedOnce();
        await middle.Engine.CreateTeamAsync("Beta", ct: Ct);
        await middle.Engine.AddMemberAsync("Beta", "Bo", ct: Ct);
        await middle.Engine.DrainTeamAsync("Beta", Ct);
        var store = ItemsOn(middle);
        var moving = store.Item(ItemId(middle, "Alpha first"))!;
        store.SaveItem(moving with { Team = "Beta" });
        var beta = middle.Scalar("SELECT id FROM teams WHERE name = 'Beta';");
        // The rows keep the team of the import; the item has another one.
        Assert.Equal(team, middle.Scalar("SELECT team_id FROM backlog_item_origins WHERE item_id = $i;", ("$i", moving.Id)));

        var old = await TargetWithItems(3, "old");
        var oldImport = await old.Engine.ImportTeamAsync(Export(middle, team, "old.yawble-team"), null, Ct);
        var nextTarget = await TargetWithItems(3, "next");
        var betaImport = await nextTarget.Engine.ImportTeamAsync(Export(middle, beta, "beta.yawble-team"), null, Ct);

        // The old team's file names an item it does not hold: that row is left out, the other item has its rows, nothing moved to another item.
        Assert.Equal("Alpha second B001=2:import Alpha second B001=5:import", Origins(old));
        Assert.Equal(0, old.Scalar("SELECT count(*) FROM backlog_item_origins WHERE team_id <> $t;", ("$t", oldImport.TeamId)));
        Assert.Equal(0, old.Scalar("SELECT count(*) FROM backlog_items WHERE title = 'Alpha first';"));
        // The new team's file holds the item and none of the old team's rows: it has its own row only.
        Assert.Equal("Alpha first=4:import", Origins(nextTarget));
        Assert.Equal(0, nextTarget.Scalar("SELECT count(*) FROM backlog_text_numbers;"));
        Assert.Equal(betaImport.TeamId, nextTarget.Scalar("SELECT team_id FROM backlog_item_origins;"));
    }
}

