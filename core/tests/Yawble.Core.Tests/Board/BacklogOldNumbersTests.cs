using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Concierge;
using Yawble.Core.Tests.Bus;

namespace Yawble.Core.Tests.Board;

/// <summary>
/// The numbers items had before an import: on the Backlog page's calls, in an agent's backlog tool and in the Concierge's
/// backlog_item. The two tables are written by hand here, as an import writes them.
/// </summary>
public class BacklogOldNumbersTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string At = "2026-12-20T12:00:00.0000000+00:00";
    private const string Later = "2026-12-21T12:00:00.0000000+00:00";
    private static readonly string First = new('1', 32);
    private static readonly string Second = new('2', 32);

    private sealed class Rig : IAsyncDisposable
    {
        public TempDb Db { get; } = new();
        public string Temp { get; } = Directory.CreateTempSubdirectory("yawble-oldnumbers-").FullName;
        public string DataDir => Path.Combine(Temp, "data");
        public string Docs => Path.Combine(Temp, "documents");
        public BusEngine Bus { get; private set; } = null!;
        public BoardStore Store { get; private set; } = null!;
        public BoardService Service { get; private set; } = null!;
        public ConciergeReadTools Tools { get; private set; } = null!;
        private readonly Dictionary<string, long> _teams = [];

        public static async Task<Rig> StartAsync()
        {
            var rig = new Rig();
            rig.Bus = new BusEngine(rig.Db.OpenStore(), new UnavailableRunner(), new BusOptions { IdleOffer = false });
            await rig.Bus.StartAsync(Ct);
            await rig.Bus.CreateTeamAsync("alpha", "Manager", "claude", null, Ct);
            await rig.Bus.CreateTeamAsync("beta", "Manager", "claude", null, Ct);
            foreach (var t in await rig.Bus.TeamsAsync(Ct)) rig._teams[t.Name] = t.Id;
            rig.Store = new BoardStore(rig.Db.ConnectionString);
            rig.Service = new BoardService(rig.Store, rig.Bus) { DataDir = rig.DataDir, DocumentsOf = _ => Directory.CreateDirectory(rig.Docs).FullName };
            rig.Tools = new ConciergeReadTools(rig.Bus, (method, p, ct) => rig.Service.DispatchAsync(method, p, ct), rig.Db.ConnectionString, remote: false);
            return rig;
        }

        /// <summary>An item of the team, dispatched to it as an imported one is: the team it was sent to, and no history row.</summary>
        public ItemRow Item(string title, string body = "spec", string team = "alpha")
        {
            var item = Store.AddItem(title, body, team, BacklogTypes.Fix);
            Store.SaveItem(item with { State = "ready", DispatchedTeam = team, DispatchedAt = At });
            return Store.Item(item.Id)!;
        }

        public void Origin(ItemRow item, long was, string uid, string? at = At, string team = "alpha") =>
            Exec("INSERT INTO backlog_item_origins (item_id, team_id, was_number, import_uid, imported_at, how) VALUES ($i, $t, $n, $u, $a, 'import');",
                ("$i", item.Id), ("$t", _teams[team]), ("$n", was), ("$u", uid), ("$a", (object?)at ?? DBNull.Value));

        public void Mark(ItemRow item, long was, string uid, string team = "alpha") =>
            Exec("INSERT INTO backlog_text_numbers (item_id, team_id, was_number, import_uid, times) VALUES ($i, $t, $n, $u, 9);",
                ("$i", item.Id), ("$t", _teams[team]), ("$n", was), ("$u", uid));

        public void Exec(string sql, params (string, object)[] args)
        {
            using var c = new SqliteConnection(Db.ConnectionString);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (k, v) in args) cmd.Parameters.AddWithValue(k, v);
            cmd.ExecuteNonQuery();
        }

        public void Delete(ItemRow item)
        {
            Store.SaveItem(item with { ArchivedAt = Store.Now() });
            Assert.True(Store.DeleteItem(item.Id));
        }

        public async Task<JsonObject> Detail(ItemRow item) =>
            (await Service.DispatchAsync("backlog.item", new JsonObject { ["id"] = item.Id }, Ct))!.AsObject();

        public string Agent(string action, string label, string team = "alpha") =>
            Service.BacklogTool(new RunContext(Bus, 1, new MemberRef(1, _teams[team], team, "Manager", MemberRole.Manager), []),
                new JsonObject { ["action"] = action, ["item"] = label });

        public Task<string> Concierge(string label) => Tools.CallAsync("backlog_item", new JsonObject { ["item"] = label }, Ct);

        public string File(string root, string label, string name, string text)
        {
            var dir = Directory.CreateDirectory(Path.Combine(root, label)).FullName;
            var path = Path.Combine(dir, name);
            System.IO.File.WriteAllText(path, text);
            return path;
        }

        public async ValueTask DisposeAsync()
        {
            await Bus.DisposeAsync();
            Db.Dispose();
            try { Directory.Delete(Temp, recursive: true); } catch (IOException) { }
        }
    }

    private static string Wire(JsonNode? node) => node!.ToJsonString();

    private static string Json(object o) => JsonSerializer.Serialize(o);

    // ---------------------------------------------------------------- the Backlog page's calls

    [Fact]
    public async Task ListAndItem_SayTheNumbersAnItemHad_NewestImportFirst_UnknownTimeLast()
    {
        await using var rig = await Rig.StartAsync();
        var own = rig.Item("made here");
        var item = rig.Item("imported");
        rig.Origin(item, 7, First, at: null);
        rig.Origin(item, 5, Second, Later);
        rig.Origin(item, 6, new string('3', 32), At);

        var expected = Json(new[]
        {
            new { label = "B005", importedAt = (string?)Later },
            new { label = "B006", importedAt = (string?)At },
            new { label = "B007", importedAt = (string?)null },
        });
        var list = (await rig.Service.DispatchAsync("backlog.list", new JsonObject(), Ct))!.AsArray().OfType<JsonObject>().ToDictionary(o => o["id"]!.GetValue<long>());
        Assert.Equal(expected, Wire(list[item.Id]["was"]));
        Assert.Equal("[]", Wire(list[own.Id]["was"]));
        Assert.Equal(expected, Wire((await rig.Detail(item))["was"]));
        Assert.Equal("[]", Wire((await rig.Detail(own))["oldNumbers"]));
    }

    [Fact]
    public async Task TheItem_SaysWhatEachOldNumberInItsTextIsNow_ItselfAndDeletedToo()
    {
        await using var rig = await Rig.StartAsync();
        var mine = rig.Item("mine with the old number"); // B001 here is another item than the old B001
        var item = rig.Item("imported", "see B001, B002 and B003; B009 was never one");
        var other = rig.Item("the other one");
        var gone = rig.Item("gone");
        rig.Origin(item, 1, First);
        rig.Origin(other, 2, First);
        rig.Origin(gone, 3, First);
        foreach (var n in new[] { 1, 2, 3, 9 }) rig.Mark(item, n, First); // 9 has no row: nothing is said
        rig.Delete(gone);

        Assert.Equal(
            $$"""[{"label":"B001","id":{{item.Id}},"now":"B002","title":"imported","self":true},""" +
            $$"""{"label":"B002","id":{{other.Id}},"now":"B003","title":"the other one","self":false},""" +
            """{"label":"B003","id":null,"now":null,"title":null,"self":false}]""",
            Wire((await rig.Detail(item))["oldNumbers"]));
        Assert.Equal("[]", Wire((await rig.Detail(mine))["oldNumbers"]));
    }

    [Fact]
    public async Task TheSameOldNumberOfTwoImports_IsFollowedByTheMarksOwnImport()
    {
        await using var rig = await Rig.StartAsync();
        var one = rig.Item("first import's");
        var two = rig.Item("second import's", team: "beta");
        var reader = rig.Item("names B009", team: "beta");
        rig.Origin(one, 9, First);
        rig.Origin(two, 9, Second, team: "beta");
        rig.Mark(reader, 9, Second, team: "beta");

        var note = Assert.Single((await rig.Detail(reader))["oldNumbers"]!.AsArray())!;
        Assert.Equal(two.Label, note["now"]!.GetValue<string>());
    }

    // ---------------------------------------------------------------- the agents' backlog tool

    [Fact]
    public async Task Show_EndsWithOneLinePerOldNumberInTheText_AndATypedOneGetsNone()
    {
        await using var rig = await Rig.StartAsync();
        var mine = rig.Item("mine");
        var item = rig.Item("imported", "see B001, B002, B003; B001 was typed after");
        var moved = rig.Item("moved away", team: "beta");
        var gone = rig.Item("gone");
        rig.Origin(item, 1, First);
        rig.Origin(moved, 2, First); // imported into alpha, meant for beta since
        rig.Origin(gone, 3, First);
        rig.Delete(gone);

        // No mark: the look-up works (a team imported before has none), and no line stands under the text.
        Assert.DoesNotContain("from before the import", rig.Agent("show", item.Label));

        foreach (var n in new[] { 1, 2, 3 }) rig.Mark(item, n, First);
        Assert.EndsWith(
            $"B001 was typed after\n\nB001 in this text, from before the import, is this item ({item.Label})\n" +
            $"B002 in this text, from before the import, is now {moved.Label}, which is not your team's item\n" +
            "B003 in this text, from before the import, was an item that has since been deleted",
            rig.Agent("show", item.Label));
        Assert.DoesNotContain("moved away", rig.Agent("show", item.Label));
        Assert.DoesNotContain("from before", rig.Agent("show", mine.Label).Split("spec")[1]);
    }

    [Fact]
    public async Task ANumberAskedForThatIsAlsoAnOldOne_IsSaidInTheShownItem_AndInTheRefusal()
    {
        await using var rig = await Rig.StartAsync();
        var mine = rig.Item("mine");             // B001
        var unsent = rig.Store.AddItem("never sent", "", "alpha", BacklogTypes.Fix); // B002
        var item = rig.Item("imported");         // B003
        rig.Origin(item, 1, First);
        rig.Origin(item, 2, Second);

        Assert.StartsWith($"Note: B001 is also an old number from before an import: in imported texts it means {item.Label} imported.\n\n{mine.Label} [ready]", rig.Agent("show", mine.Label));
        var refused = Assert.Throws<BusRefusal>(() => rig.Agent("show", unsent.Label));
        Assert.Equal($"B002 was not dispatched to your team. B002 is also an old number from before an import: in imported texts it means {item.Label} imported.", refused.Message);
        Assert.Equal("B001 was not dispatched to your team", Assert.Throws<BusRefusal>(() => rig.Agent("show", "B001", team: "beta")).Message);
    }

    [Fact]
    public async Task Was_NamesEveryItemOfTheCallersTeamThatHadTheNumber_ArchivedAndDeletedToo()
    {
        await using var rig = await Rig.StartAsync();
        var one = rig.Item("first import's");
        var two = rig.Item("second import's");
        var gone = rig.Item("gone");
        var theirs = rig.Item("beta's secret", team: "beta");
        rig.Origin(one, 9, First);
        rig.Origin(two, 9, Second);
        rig.Origin(gone, 9, new string('3', 32));
        rig.Origin(theirs, 8, First, team: "beta");
        rig.Store.SaveItem(two with { ArchivedAt = rig.Store.Now() });
        rig.Delete(gone);

        Assert.Equal(
            $"B009, before the import, is now {one.Label} first import's\n" +
            $"B009, before the import, is now {two.Label} second import's\n" +
            "B009, before the import, was an item that has since been deleted",
            rig.Agent("was", "B009"));
        Assert.Equal("No item of your team had the number B008 before an import.", rig.Agent("was", "B008"));
        Assert.Equal("No item of your team had the number B007 before an import.", rig.Agent("was", "B007"));
        Assert.Equal($"B008, before the import, is now {theirs.Label} beta's secret", rig.Agent("was", "B008", team: "beta"));
        Assert.Equal("No item of your team had the number B009 before an import.", rig.Agent("was", "B009", team: "beta"));
    }

    // ---------------------------------------------------------------- the Concierge

    [Fact]
    public async Task TheConcierge_SaysTheOldNumbers_AndFindsAnItemByOne_WithItsTeam()
    {
        await using var rig = await Rig.StartAsync();
        var item = rig.Item("imported", "see B007");
        var theirs = rig.Item("beta's", team: "beta");
        rig.Origin(item, 7, First, at: null);
        rig.Origin(theirs, 7, Second, team: "beta");
        rig.Mark(item, 7, First);

        var shown = await rig.Concierge(item.Label);
        Assert.Contains("Was B007 before the import\n", shown.ReplaceLineEndings("\n"));
        Assert.Contains($"B007 in this text, from before the import, is this item ({item.Label})", shown);
        var found = await rig.Concierge("B007");
        Assert.Contains($"there is no item B007. B007 is also an old number from before an import: {item.Label} imported (team alpha); {theirs.Label} beta's (team beta).", found);
        await Assert.ThrowsAsync<ArgumentException>(() => rig.Concierge("B008"));
    }

    // ---------------------------------------------------------------- an item's files in the team's documents

    [Fact]
    public async Task Show_OfAnImportedItem_ListsItsOwnFiles_NeverThoseOfTheItemThatHadItsNumber()
    {
        await using var rig = await Rig.StartAsync();
        var spare = rig.Item("made here");      // B001
        var first = rig.Item("was B004");       // B002
        var second = rig.Item("was B002");      // B003
        rig.Origin(first, 4, First);
        rig.Origin(second, 2, First);
        // The import put each item's files under its new number; the team's documents still have them under the old one.
        rig.File(Path.Combine(rig.DataDir, "backlog"), first.Label, "first.txt", "first item's");
        rig.File(Path.Combine(rig.DataDir, "backlog"), second.Label, "second.txt", "second item's");
        var documents = Path.Combine(rig.Docs, "attachments");
        var ofFirst = rig.File(documents, "B004", "first.txt", "first item's");
        var ofSecond = rig.File(documents, "B002", "second.txt", "second item's");

        var shownFirst = rig.Agent("show", first.Label);
        Assert.Contains(ofFirst, shownFirst);
        Assert.DoesNotContain("second.txt", shownFirst);
        Assert.Contains(ofSecond, rig.Agent("show", second.Label));

        // Sent again from here: the folder of its new number is written, and is the one listed.
        rig.Store.AddDispatch(first.Id, "alpha", 1, "person");
        var again = BacklogFiles.CopyTo(rig.DataDir, first.Label, rig.Docs);
        var shownAgain = rig.Agent("show", first.Label);
        Assert.Contains(Assert.Single(again), shownAgain);
        Assert.DoesNotContain(ofFirst, shownAgain);
    }

    [Fact]
    public async Task LookingUpAndShowing_ChangeNoTextMessageOrFile()
    {
        await using var rig = await Rig.StartAsync();
        var item = rig.Item("imported B007", "see B007");
        rig.Origin(item, 7, First);
        rig.Mark(item, 7, First);
        var file = rig.File(rig.Docs, "notes", "about.md", "B007 is in here");
        var before = (rig.Store.Item(item.Id), File: System.IO.File.ReadAllBytes(file), Messages: (await rig.Bus.MessagesFromAsync(0, 200, Ct)).Select(m => m.Payload).ToList());

        rig.Agent("show", item.Label);
        rig.Agent("was", "B007");
        await rig.Detail(item);
        await rig.Concierge("B007");

        Assert.Equal(before.Item1, rig.Store.Item(item.Id));
        Assert.Equal(before.File, System.IO.File.ReadAllBytes(file));
        Assert.Equal(before.Messages, (await rig.Bus.MessagesFromAsync(0, 200, Ct)).Select(m => m.Payload));
    }
}
