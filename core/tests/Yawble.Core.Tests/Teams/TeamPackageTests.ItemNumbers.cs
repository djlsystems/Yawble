using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Board;
using Yawble.Core.Teams;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>An import writes the old number of each item it brings, and marks the old numbers that stand in the items' texts.</summary>
public partial class TeamPackageTests
{
    /// <summary>The first item's spec: B002 twice and B001 (its own old number) twice stand as references; the rest are not.</summary>
    private const string FirstSpec =
        "After B002 and B002 again. This is B001, see B001 above. Never: B007, src/B002/x.cs, feature/B002-fix, `B002`, "
        + "https://example.com/B002, \"B002 quoted\", B0020, B2.";

    private static readonly string AnUid = new('a', 32);

    /// <summary>Team Alpha with two items: "first" (spec above) and "second B001" (the number in its title).</summary>
    private async Task<(Computer Source, long TeamId)> SourceWithNumbers(string name = "numbers-source", string team = "Alpha")
    {
        var pc = await NewComputer(name);
        var id = await pc.Engine.CreateTeamAsync(team, ct: Ct);
        await pc.Engine.AddMemberAsync(team, "Ada", ct: Ct);
        await pc.Engine.DrainTeamAsync(team, Ct);
        ItemsOn(pc).AddItem(team + " first", FirstSpec, team);
        ItemsOn(pc).AddItem(team + " second B001", "", team);
        return (pc, id);
    }

    private static string Marks(Computer pc) => pc.Text(
        "SELECT group_concat(s, ' ') FROM (SELECT i.title || ':' || n.was_number || 'x' || n.times AS s FROM backlog_text_numbers n "
        + "JOIN backlog_items i ON i.id = n.item_id ORDER BY i.id, n.was_number);") ?? "";

    private static string Origins(Computer pc) => pc.Text(
        "SELECT group_concat(s, ' ') FROM (SELECT coalesce(i.title, '-') || '=' || o.was_number || ':' || o.how AS s FROM backlog_item_origins o "
        + "LEFT JOIN backlog_items i ON i.id = o.item_id ORDER BY o.was_number, o.id);") ?? "";

    private static bool IsUid(string? s) => s is { Length: 32 } && s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static string WithoutTables(string file, params string[] names)
    {
        var changed = file + "." + Guid.NewGuid().ToString("N");
        File.Copy(file, changed);
        using var zip = ZipFile.Open(changed, ZipArchiveMode.Update);
        var entry = zip.GetEntry("manifest.json")!;
        string text;
        using (var r = new StreamReader(entry.Open())) text = r.ReadToEnd();
        var manifest = JsonNode.Parse(text)!.AsObject();
        var tables = (JsonArray)manifest["tables"]!;
        foreach (var t in tables.Where(t => names.Contains(t!["name"]!.GetValue<string>())).ToList()) tables.Remove(t);
        foreach (var n in names) zip.GetEntry("db/" + n + ".jsonl")?.Delete();
        entry.Delete();
        using var w = new StreamWriter(zip.CreateEntry("manifest.json").Open(), new UTF8Encoding(false));
        w.Write(manifest.ToJsonString());
        return changed;
    }

    [Fact]
    public async Task AnImport_WritesEachItemsOldNumber_AndMarksOnlyTheReferencesToTheTeamsOwnList()
    {
        var (source, id) = await SourceWithNumbers();
        var file = Export(source, id);
        var target = await TargetWithItems();
        // Items of its own that use the same numbers, and one that names the numbers in its text.
        ItemsOn(target).AddItem("own mention", "B001 and B002 and B003", null);

        var imported = await target.Engine.ImportTeamAsync(file, null, Ct);

        var first = ItemId(target, "Alpha first");
        Assert.Equal(first + 1, ItemId(target, "Alpha second B001"));
        Assert.Equal("Alpha first=1:import Alpha second B001=2:import", Origins(target));
        Assert.Equal(2, target.Scalar("SELECT count(*) FROM backlog_item_origins WHERE team_id = $t;", ("$t", imported.TeamId)));
        Assert.Equal(2, target.Scalar("SELECT count(DISTINCT item_id) FROM backlog_item_origins WHERE item_id >= $f;", ("$f", first)));
        var uid = target.Text("SELECT min(import_uid) FROM backlog_item_origins;");
        Assert.True(IsUid(uid));
        Assert.Equal(1, target.Scalar("SELECT count(DISTINCT import_uid) FROM backlog_item_origins;"));
        Assert.Equal(2, target.Scalar("SELECT count(*) FROM backlog_item_origins WHERE imported_at IS NOT NULL AND how = 'import' AND source_team IS NOT NULL;"));
        Assert.True(Guid.TryParse(target.Text("SELECT source_team FROM backlog_item_origins LIMIT 1;"), out _));

        // The number that stands twice, the item naming itself, a number in a title; none for B007, a path, a branch, code, a link, a quotation.
        Assert.Equal("Alpha first:1x2 Alpha first:2x2 Alpha second B001:1x1", Marks(target));
        Assert.Equal(3, target.Scalar("SELECT count(*) FROM backlog_text_numbers WHERE import_uid = $u AND team_id = $t;", ("$u", uid), ("$t", imported.TeamId)));
        Assert.Equal(0, target.Scalar("SELECT count(*) FROM backlog_text_numbers n JOIN backlog_items i ON i.id = n.item_id WHERE i.title LIKE 'own%';"));
    }

    [Fact]
    public async Task AnItemTheFileCallsDerived_GetsNoMark_AndANumberTheFileMarksKeepsItsEarlierUid()
    {
        var (source, id) = await SourceWithNumbers();
        source.Exec("INSERT INTO backlog_item_origins (item_id, team_id, was_number, import_uid, how) VALUES (1, $t, 11, $u, 'derived');", ("$t", id), ("$u", new string('c', 32)));
        source.Exec("INSERT INTO backlog_text_numbers (item_id, team_id, was_number, import_uid, times) VALUES (2, $t, 1, $u, 1);", ("$t", id), ("$u", AnUid));
        var target = await TargetWithItems();

        await target.Engine.ImportTeamAsync(Export(source, id), null, Ct);

        // This import writes its own row for each item, and the file's earlier row of the item stays beside it.
        Assert.Equal("Alpha first=1:import Alpha second B001=2:import Alpha first=11:derived", Origins(target));
        Assert.Equal("Alpha second B001:1x1", Marks(target));
        Assert.Equal(AnUid, target.Text("SELECT import_uid FROM backlog_text_numbers;"));
        Assert.NotEqual(AnUid, target.Text("SELECT import_uid FROM backlog_item_origins LIMIT 1;"));
    }

    [Theory]
    [InlineData("not-a-uid")]
    [InlineData("")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public async Task AUidInTheFileThatThisAppDoesNotWrite_IsNotKept(string uid)
    {
        var (source, id) = await SourceWithNumbers();
        source.Exec("INSERT INTO backlog_text_numbers (item_id, team_id, was_number, import_uid, times) VALUES (2, $t, 1, $u, 1);", ("$t", id), ("$u", uid));
        var target = await TargetWithItems();

        await target.Engine.ImportTeamAsync(Export(source, id), null, Ct);

        Assert.Equal(target.Text("SELECT import_uid FROM backlog_item_origins LIMIT 1;"), target.Text("SELECT import_uid FROM backlog_text_numbers WHERE item_id = $i;", ("$i", ItemId(target, "Alpha second B001"))));
    }

    [Fact]
    public async Task AFileWithoutTheTwoTables_ImportsLikeAnyOther()
    {
        var (source, id) = await SourceWithNumbers();
        var older = WithoutTables(Export(source, id), "backlog_item_origins", "backlog_text_numbers");
        using (var zip = ZipFile.OpenRead(older)) Assert.Null(zip.GetEntry("db/backlog_item_origins.jsonl"));
        var target = await TargetWithItems();

        await target.Engine.ImportTeamAsync(older, null, Ct);

        Assert.Equal("Alpha first=1:import Alpha second B001=2:import", Origins(target));
        Assert.Equal("Alpha first:1x2 Alpha first:2x2 Alpha second B001:1x1", Marks(target));
    }

    [Fact]
    public async Task TwoImportsOneAfterTheOther_EachHaveTheirOwnUid_AndTheSameOldNumbersDoNotClash()
    {
        var (source, id) = await SourceWithNumbers();
        var (other, otherId) = await SourceWithNumbers("numbers-other", "Beta");
        var target = await TargetWithItems();

        var one = await target.Engine.ImportTeamAsync(Export(source, id), null, Ct);
        var two = await target.Engine.ImportTeamAsync(Export(other, otherId, "beta.yawble-team"), null, Ct);

        Assert.Equal("Alpha first=1:import Beta first=1:import Alpha second B001=2:import Beta second B001=2:import", Origins(target));
        Assert.Equal(2, target.Scalar("SELECT count(DISTINCT import_uid) FROM backlog_item_origins;"));
        foreach (var team in new[] { one.TeamId, two.TeamId })
        {
            Assert.Equal(1, target.Scalar("SELECT count(DISTINCT import_uid) FROM backlog_item_origins WHERE team_id = $t;", ("$t", team)));
            Assert.Equal(3, target.Scalar("SELECT count(*) FROM backlog_text_numbers WHERE team_id = $t;", ("$t", team)));
            Assert.Equal(target.Text("SELECT min(import_uid) FROM backlog_item_origins WHERE team_id = $t;", ("$t", team)),
                target.Text("SELECT min(import_uid) FROM backlog_text_numbers WHERE team_id = $t;", ("$t", team)));
        }
        Assert.Equal("Alpha first:1x2 Alpha first:2x2 Alpha second B001:1x1 Beta first:1x2 Beta first:2x2 Beta second B001:1x1", Marks(target));
    }

    [Fact]
    public async Task ACopy_GetsItsOwnRows_AndTheOriginalKeepsItsOwn()
    {
        var (source, id) = await SourceWithNumbers();
        var file = Export(source, id);
        var first = await source.Engine.ImportTeamAsync(file, "Alpha 2", Ct, asCopy: true);
        var second = await source.Engine.ImportTeamAsync(file, "Alpha 3", Ct, asCopy: true);

        Assert.Equal(4, Count(source, "SELECT count(*) FROM backlog_item_origins;"));
        Assert.Equal(0, Count(source, "SELECT count(*) FROM backlog_item_origins WHERE team_id = $t;", ("$t", id)));
        Assert.Equal(2, Count(source, "SELECT count(DISTINCT import_uid) FROM backlog_item_origins;"));
        Assert.Equal(3, Count(source, "SELECT count(*) FROM backlog_text_numbers WHERE team_id = $t;", ("$t", first.TeamId)));
        Assert.Equal(3, Count(source, "SELECT count(*) FROM backlog_text_numbers WHERE team_id = $t;", ("$t", second.TeamId)));

        static long Count(Computer pc, string sql, params (string, object?)[] args) => pc.Scalar(sql, args);
    }

    [Fact]
    public async Task AFailedImport_LeavesNoRowOfTheList()
    {
        var (source, id) = await SourceWithNumbers();
        var file = Export(source, id);
        var target = await TargetWithItems();
        var temp = Path.Combine(_dir, "temp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        // The origin rows are written first and the marks after: the mark that cannot be written takes the rows back with it.
        target.Exec("CREATE TRIGGER fail_mark BEFORE INSERT ON backlog_text_numbers BEGIN SELECT RAISE(ABORT, 'no mark'); END;");
        var items = target.Scalar("SELECT count(*) FROM backlog_items;");
        var teams = target.Scalar("SELECT count(*) FROM teams;");

        Assert.ThrowsAny<Exception>(() => TeamPackageImport.Apply(file, target.Db.ConnectionString, null, ContextOf(target, temp, null)));

        Assert.Equal((0L, 0L, items, teams), (target.Scalar("SELECT count(*) FROM backlog_item_origins;"), target.Scalar("SELECT count(*) FROM backlog_text_numbers;"),
            target.Scalar("SELECT count(*) FROM backlog_items;"), target.Scalar("SELECT count(*) FROM teams;")));
    }

    [Fact]
    public async Task DeletingAnImportedItem_TakesItsMarks_AndKeepsItsOriginWithNoItem()
    {
        var (source, id) = await SourceWithNumbers();
        var target = await TargetWithItems();
        await target.Engine.ImportTeamAsync(Export(source, id), null, Ct);
        var store = ItemsOn(target);
        var item = store.Item(ItemId(target, "Alpha first"))!;
        store.SaveItem(item with { ArchivedAt = store.Now() });

        Assert.True(store.DeleteItem(item.Id));

        Assert.Equal("Alpha second B001:1x1", Marks(target));
        Assert.Equal("-=1:import Alpha second B001=2:import", Origins(target));
    }

    [Fact]
    public async Task AnEdit_LowersAMark_NeverAddsOne_AndOtherChangesLeaveThemAlone()
    {
        var (source, id) = await SourceWithNumbers();
        var target = await TargetWithItems();
        await target.Engine.ImportTeamAsync(Export(source, id), null, Ct);
        var store = ItemsOn(target);
        var item = store.Item(ItemId(target, "Alpha first"))!;
        const string Both = "Alpha first:1x2 Alpha first:2x2 Alpha second B001:1x1";
        Assert.Equal(Both, Marks(target));

        // A move, a type, a state, a team change and a new title with the same numbers.
        store.SaveItem(item with { Position = 99, Team = null, State = item.State, Title = "Alpha first" });
        Assert.Equal(Both, Marks(target));

        // One reference fewer: marked for that many.
        store.SaveItem(item with { Body = FirstSpec.Replace("see B001 above", "see above") });
        Assert.Equal("Alpha first:1x1 Alpha first:2x2 Alpha second B001:1x1", Marks(target));

        // A number that no longer stands there loses its mark; a new one is not marked.
        store.SaveItem(item with { Body = "This is B001. Now B005 and B004 too." });
        Assert.Equal("Alpha first:1x1 Alpha second B001:1x1", Marks(target));

        // More often than marked: the number may mean the item itself now, so the mark goes.
        store.SaveItem(item with { Body = "B001 B001" });
        Assert.Equal("Alpha second B001:1x1", Marks(target));

        // The title counts too, and an item of its own never gets one.
        var other = store.Item(ItemId(target, "Alpha second B001"))!;
        store.SaveItem(other with { Title = "Alpha second" });
        Assert.Equal("", Marks(target));
        var own = store.AddItem("own", "", null);
        store.SaveItem(own with { Body = "B001 B002" });
        store.SaveItem(other with { Title = "Alpha second B001" });
        Assert.Equal("", Marks(target));
    }

    // ------------------------------------------------------------------ 0133: the list saved for a team imported before

    private static string DerivedRows(Computer pc) => pc.Text(
        "SELECT group_concat(s, ' ') FROM (SELECT o.item_id || '=' || o.was_number || ':' || o.how || ':' || coalesce(o.imported_at, '-') || ':' || coalesce(o.source_team, '-') AS s "
        + "FROM backlog_item_origins o ORDER BY o.item_id);") ?? "";

    [Fact]
    public async Task TheItemRepair_SavesTheListFromTheProof_ForTheItemsUpToTheHighestOneProved_AndNoMarks()
    {
        var target = await ImportedWithOldLabels();
        var live = ItemId(target, "Alpha live");
        var old = ItemId(target, "Alpha archived");
        // Made here after the import (the team's, with a number above every proved item), and an item of its own sent to the team.
        var after = ItemsOn(target).AddItem("Alpha after", "mentions B001", "Alpha");
        Dispatch(target, "Alpha", 1);

        RunItemRepair(target);

        Assert.Equal($"{live}=1:derived:-:- {old}=2:derived:-:-", DerivedRows(target));
        Assert.Equal(1, target.Scalar("SELECT count(DISTINCT import_uid) FROM backlog_item_origins;"));
        Assert.True(IsUid(target.Text("SELECT import_uid FROM backlog_item_origins LIMIT 1;")));
        Assert.Equal(0, target.Scalar("SELECT count(*) FROM backlog_text_numbers;"));
        Assert.Equal(0, target.Scalar("SELECT count(*) FROM backlog_item_origins WHERE item_id IN ($a, 1, 2, 3);", ("$a", after.Id)));
    }

    [Fact]
    public async Task TheItemRepair_SavesNoList_WhenTheProofsContradict()
    {
        var target = await ImportedWithOldLabels();
        // One dispatch's message now names another item: the proofs no longer give one number for the team.
        target.Exec("UPDATE messages SET payload = json_set(payload, '$.item', 'B004') WHERE seq = $d;", ("$d", WorkOf(target, "Alpha gone")));

        RunItemRepair(target);

        Assert.Equal(0, target.Scalar("SELECT count(*) FROM backlog_item_origins;"));
        Assert.Equal(0, target.Scalar("SELECT count(*) FROM backlog_text_numbers;"));
    }

    [Fact]
    public async Task TheItemRepair_SavesNoList_WithoutProof_OrForATeamNeverImported()
    {
        var target = await ImportedWithOldLabels();
        target.Exec("UPDATE backlog_items SET dispatched_deliverable = NULL;");
        RunItemRepair(target);
        Assert.Equal(0, target.Scalar("SELECT count(*) FROM backlog_item_origins;"));

        var (source, _) = await SourceWithItems("items-never");
        source.Exec("DELETE FROM backlog_dispatches WHERE id = (SELECT min(id) FROM backlog_dispatches);");
        RunItemRepair(source);
        Assert.Equal(0, source.Scalar("SELECT count(*) FROM backlog_item_origins;"));
    }
}
