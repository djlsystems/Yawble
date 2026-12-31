using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Board;

/// <summary>
/// Done's true total for the filters and the one-step Clear of all of it: board.list's doneMember / doneQ, doneTotal,
/// doneMark and doneFilter, and board.clearDone's { filter: { team?, member?, q?, upTo } }. The mark is the order the time
/// lines arrived in, never a clock: a card that reaches Done after it stays, with an older updated_at too.
/// </summary>
public class BoardDoneFilterTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Old = "2020-01-01T00:00:00.0000000+00:00";

    private sealed class Rig : IAsyncDisposable
    {
        public TempDb Db { get; } = new();
        public BusEngine Bus { get; private set; } = null!;
        public BoardStore Store { get; private set; } = null!;
        public BoardService Service { get; private set; } = null!;
        public int Changes;

        public static async Task<Rig> StartAsync()
        {
            var rig = new Rig();
            rig.Bus = new BusEngine(rig.Db.OpenStore(), new UnavailableRunner());
            await rig.Bus.StartAsync(Ct);
            await rig.Bus.CreateTeamAsync("payments", "Manager", "claude", null, Ct);
            await rig.Bus.CreateTeamAsync("billing", "Manager", "claude", null, Ct);
            rig.Store = new BoardStore(rig.Db.ConnectionString);
            rig.Service = new BoardService(rig.Store, rig.Bus) { Changed = () => Interlocked.Increment(ref rig.Changes) };
            return rig;
        }

        public CardRow Done(string team, string? member = null, string title = "done card", string body = "", string? at = null) =>
            Store.AddCard(team, member, null, title, body, "done", Lanes.Done, null, at);

        public CardRow Todo(string team, string title = "todo card") =>
            Store.AddCard(team, null, null, title, "", "queued", Lanes.Todo, null);

        public async Task<JsonObject> Call(string method, object p) =>
            (await Service.DispatchAsync(method, JsonSerializer.SerializeToNode(p)!.AsObject(), Ct))!.AsObject();

        public Task<JsonObject> List(object p) => Call("board.list", p);

        public async Task<int> Clear(object filter) =>
            (await Call("board.clearDone", new { filter }))["cleared"]!.GetValue<int>();

        public async Task<string> Refused(string method, object p) =>
            (await Assert.ThrowsAsync<RpcException>(() => Call(method, p))).Code;

        public async ValueTask DisposeAsync()
        {
            await Bus.DisposeAsync();
            Db.Dispose();
        }
    }

    private static string Mark(JsonObject list) => list["doneMark"]!.GetValue<string>();

    private static List<long> Ids(JsonObject list) => [.. list["cards"]!.AsArray().Select(c => c!["id"]!.GetValue<long>()).Order()];

    private static int Int(JsonObject o, string key) => o[key]!.GetValue<int>();

    private static bool Cleared(Rig rig, CardRow c) => rig.Store.Card(c.Id)!.ClearedAt is not null;

    // ------------------------------------------------------------------ the list

    [Fact]
    public async Task List_WithoutTheNewParams_AnswersAsBefore_PlusTheMarkAndAnEmptyFilter()
    {
        await using var rig = await Rig.StartAsync();
        var a = rig.Done("payments", "Ada");
        var todo = rig.Todo("payments");

        var list = await rig.List(new { });
        Assert.Equal([a.Id, todo.Id], Ids(list));
        Assert.Equal(1, Int(list, "doneTotal"));
        Assert.False(list["doneMore"]!.GetValue<bool>());
        Assert.False(string.IsNullOrEmpty(Mark(list)));
        Assert.Null(list["doneFilter"]!["member"]);
        Assert.Null(list["doneFilter"]!["q"]);
        // Empty and blank texts are no filter.
        var blank = await rig.List(new { doneMember = "", doneQ = "   " });
        Assert.Equal([a.Id, todo.Id], Ids(blank));
        Assert.Null(blank["doneFilter"]!["member"]);
        Assert.Null(blank["doneFilter"]!["q"]);
    }

    [Fact]
    public async Task List_NarrowsOnlyTheDoneCards_ByMemberAndSearch_AndCountsTheSameFilter()
    {
        await using var rig = await Rig.StartAsync();
        var adaNeedle = rig.Done("payments", "Ada", "Alpha needle");
        var bob = rig.Done("payments", "Bob", "Beta");
        var billAda = rig.Done("billing", "Ada", "Gamma Needle");
        var percent = rig.Done("payments", "Cy", "Delta", body: "50% off");
        var underscore = rig.Done("payments", "Cy", "Eps", body: "a_b");
        var plain = rig.Done("payments", "Cy", "Zeta", body: "axb");
        var todo = rig.Todo("payments", "unrelated");

        var ada = await rig.List(new { doneMember = "ADA" });
        Assert.Equal([adaNeedle.Id, billAda.Id, todo.Id], Ids(ada)); // the open lane is as before
        Assert.Equal(2, Int(ada, "doneTotal"));
        Assert.Equal("ADA", ada["doneFilter"]!["member"]!.GetValue<string>());

        var needle = await rig.List(new { doneQ = "  NEEDLE " });
        Assert.Equal([adaNeedle.Id, billAda.Id, todo.Id], Ids(needle));
        Assert.Equal("NEEDLE", needle["doneFilter"]!["q"]!.GetValue<string>()); // trimmed

        var both = await rig.List(new { team = "payments", doneMember = "ada", doneQ = "needle" });
        Assert.Equal([adaNeedle.Id, todo.Id], Ids(both));
        Assert.Equal(1, Int(both, "doneTotal"));

        var none = await rig.List(new { doneMember = "bob", doneQ = "needle" });
        Assert.Equal([todo.Id], Ids(none));
        Assert.Equal(0, Int(none, "doneTotal"));

        // The search also reads the member, the team name and the body; % _ and \ stand for themselves.
        Assert.Equal(1, Int(await rig.List(new { doneQ = "bob" }), "doneTotal"));
        Assert.Equal(1, Int(await rig.List(new { doneQ = "BILLING" }), "doneTotal"));
        Assert.Equal([percent.Id], Ids(await rig.List(new { team = "payments", doneQ = "%" })).Except([todo.Id]).ToList());
        Assert.Equal([underscore.Id], Ids(await rig.List(new { team = "payments", doneQ = "_" })).Except([todo.Id]).ToList());
        Assert.Equal(0, Int(await rig.List(new { doneQ = @"\" }), "doneTotal"));
        Assert.DoesNotContain(plain.Id, Ids(await rig.List(new { doneQ = "a_b" })));
        Assert.Equal(1, Int(await rig.List(new { doneQ = "a_b" }), "doneTotal"));
        Assert.Equal(1, Int(await rig.List(new { doneQ = "50%" }), "doneTotal"));
        Assert.Equal(0, Int(await rig.List(new { doneQ = "5%0" }), "doneTotal"));
        Assert.NotNull(bob);
    }

    [Fact]
    public async Task List_DoneIsCappedAfterTheFilter_AndTheTotalCountsBeyondIt()
    {
        await using var rig = await Rig.StartAsync();
        for (var i = 0; i < 230; i++) rig.Done("payments", i % 2 == 0 ? "Ada" : "Bob");
        rig.Done("billing", "Ada");

        var ada = await rig.List(new { team = "payments", doneMember = "ada" });
        Assert.Equal(115, Int(ada, "doneTotal"));
        Assert.Equal(115, ada["cards"]!.AsArray().Count);
        Assert.False(ada["doneMore"]!.GetValue<bool>());

        var all = await rig.List(new { team = "payments" });
        Assert.Equal(230, Int(all, "doneTotal"));
        Assert.Equal(200, all["cards"]!.AsArray().Count);
        Assert.True(all["doneMore"]!.GetValue<bool>());
    }

    // ------------------------------------------------------------------ the one-step clear

    [Fact]
    public async Task Clear_AllOfDone_ClearsCardsBeyondTheLoaded200_AndNotTheOtherTeamOrTheOpenLanes()
    {
        await using var rig = await Rig.StartAsync();
        var payDone = Enumerable.Range(0, 230).Select(_ => rig.Done("payments")).ToList();
        var billDone = rig.Done("billing");
        var todo = rig.Todo("payments");

        var list = await rig.List(new { team = "payments" });
        Assert.Equal(200, list["cards"]!.AsArray().Count(c => c!["lane"]!.GetValue<string>() == Lanes.Done));
        Assert.Equal(230, Int(list, "doneTotal"));

        Assert.Equal(230, await rig.Clear(new { team = "payments", upTo = Mark(list) }));
        Assert.Equal(1, rig.Changes); // one board.changed
        Assert.All(payDone, c => Assert.True(Cleared(rig, c)));
        Assert.False(Cleared(rig, billDone));
        Assert.Equal(Lanes.Todo, rig.Store.Card(todo.Id)!.Lane);
        Assert.Equal(0, Int(await rig.List(new { team = "payments" }), "doneTotal"));
        Assert.Equal(1, Int(await rig.List(new { }), "doneTotal"));
        Assert.Equal(230, Int(await rig.List(new { team = "payments" }), "clearedCount"));

        // Nothing is left to clear: zero, and no second change.
        Assert.Equal(0, await rig.Clear(new { team = "payments", upTo = Mark(list) }));
        Assert.Equal(1, rig.Changes);
    }

    [Fact]
    public async Task Clear_WithoutATeam_ClearsEveryTeamsDone()
    {
        await using var rig = await Rig.StartAsync();
        var a = rig.Done("payments");
        var b = rig.Done("billing");
        var mark = Mark(await rig.List(new { }));
        Assert.Equal(2, await rig.Clear(new { upTo = mark }));
        Assert.True(Cleared(rig, a) && Cleared(rig, b));
    }

    [Fact]
    public async Task Clear_ByTeamMemberAndSearch_EachAloneAndTogether_LeavesTheHiddenOnesAlone()
    {
        await using var rig = await Rig.StartAsync();
        var payAdaNeedle = rig.Done("payments", "Ada", "Alpha needle");
        var payAda = rig.Done("payments", "Ada", "Plain");
        var payBobNeedle = rig.Done("payments", "Bob", "Beta needle");
        var billAdaNeedle = rig.Done("billing", "Ada", "Gamma needle");
        var mark = Mark(await rig.List(new { }));

        // Together: team + member + search.
        Assert.Equal(1, await rig.Clear(new { team = "PAYMENTS", member = "ada", q = " NEEDLE ", upTo = mark }));
        Assert.True(Cleared(rig, payAdaNeedle));
        Assert.False(Cleared(rig, payAda) || Cleared(rig, payBobNeedle) || Cleared(rig, billAdaNeedle));

        // The search alone (every team).
        Assert.Equal(2, await rig.Clear(new { q = "needle", upTo = mark }));
        Assert.True(Cleared(rig, payBobNeedle) && Cleared(rig, billAdaNeedle));
        Assert.False(Cleared(rig, payAda));

        // The member alone.
        Assert.Equal(1, await rig.Clear(new { member = "ADA", upTo = mark }));
        Assert.True(Cleared(rig, payAda));
        Assert.Equal(3, rig.Changes);
    }

    [Fact]
    public async Task Clear_Member_AloneAndTeamAlone_LeaveTheRest()
    {
        await using var rig = await Rig.StartAsync();
        var payBob = rig.Done("payments", "Bob");
        var billBob = rig.Done("billing", "Bob");
        var payAda = rig.Done("payments", "Ada");
        var mark = Mark(await rig.List(new { }));

        Assert.Equal(1, await rig.Clear(new { team = "billing", upTo = mark }));
        Assert.True(Cleared(rig, billBob));
        Assert.Equal(1, await rig.Clear(new { member = "bob", upTo = mark }));
        Assert.True(Cleared(rig, payBob));
        Assert.False(Cleared(rig, payAda));
    }

    [Fact]
    public async Task Clear_ACardThatReachesDoneAfterTheMark_Stays_AlsoWithAnOlderUpdatedAtThanTheMark()
    {
        await using var rig = await Rig.StartAsync();
        var before = rig.Done("payments");
        var movingIn = rig.Todo("payments");
        var mark = Mark(await rig.List(new { team = "payments" }));

        // Made in Done after the mark with a time long before it, and moved into Done with one: the order of arrival counts.
        var madeLater = rig.Done("payments", at: Old);
        rig.Store.Save(rig.Store.Card(movingIn.Id)! with { Lane = Lanes.Done, Status = "done" }, at: Old);
        Assert.Equal(Old, rig.Store.Card(madeLater.Id)!.UpdatedAt);
        Assert.Equal(Old, rig.Store.Card(movingIn.Id)!.UpdatedAt);

        Assert.Equal(1, await rig.Clear(new { team = "payments", upTo = mark }));
        Assert.True(Cleared(rig, before));
        Assert.False(Cleared(rig, madeLater));
        Assert.False(Cleared(rig, movingIn));
        Assert.Equal(2, Int(await rig.List(new { team = "payments" }), "doneTotal"));

        // With a fresh mark they go too.
        Assert.Equal(2, await rig.Clear(new { team = "payments", upTo = Mark(await rig.List(new { team = "payments" })) }));
    }

    [Fact]
    public async Task Clear_ACountedCardThatLeftDoneAndCameBack_Stays()
    {
        await using var rig = await Rig.StartAsync();
        var steady = rig.Done("payments");
        var returned = rig.Done("payments");
        var mark = Mark(await rig.List(new { team = "payments" }));

        rig.Store.Save(rig.Store.Card(returned.Id)! with { Lane = Lanes.InProgress, Status = "running" });
        rig.Store.Save(rig.Store.Card(returned.Id)! with { Lane = Lanes.Done, Status = "done" });
        Assert.Equal(Lanes.Done, rig.Store.Card(returned.Id)!.Lane);

        Assert.Equal(1, await rig.Clear(new { team = "payments", upTo = mark }));
        Assert.True(Cleared(rig, steady));
        Assert.False(Cleared(rig, returned));
    }

    [Fact]
    public async Task Clear_ADoneCardThatOnlyWaitsForAWake_StillGoes()
    {
        await using var rig = await Rig.StartAsync();
        var card = rig.Done("payments");
        var mark = Mark(await rig.List(new { team = "payments" }));
        rig.Store.AddScheduled(rig.Store.Card(card.Id)!, "2026-03-01T00:00:00.0000000+00:00", "2026-03-01T01:00:00.0000000+00:00");

        Assert.Equal(1, await rig.Clear(new { team = "payments", upTo = mark }));
        Assert.True(Cleared(rig, card));
    }

    [Fact]
    public async Task Clear_AfterAFilterClear_RestoreAndShowClearedFindTheCards()
    {
        await using var rig = await Rig.StartAsync();
        var a = rig.Done("payments", "Ada", "Alpha needle");
        var b = rig.Done("payments", "Bob", "Beta");
        Assert.Equal(1, await rig.Clear(new { team = "payments", q = "needle", upTo = Mark(await rig.List(new { })) }));

        var cleared = await rig.List(new { cleared = true, q = "needle" });
        Assert.Equal([a.Id], Ids(cleared));
        Assert.Equal([b.Id], Ids(await rig.List(new { })));

        var before = rig.Changes;
        Assert.True((await rig.Call("board.restore", new { id = a.Id }))["restored"]!.GetValue<bool>());
        Assert.Equal(before + 1, rig.Changes);
        Assert.Equal([a.Id, b.Id], Ids(await rig.List(new { })));
        Assert.Empty(Ids(await rig.List(new { cleared = true })));
    }

    [Fact]
    public async Task Clear_TheIdsFormWorksAsBefore()
    {
        await using var rig = await Rig.StartAsync();
        var a = rig.Done("payments");
        var b = rig.Done("payments");
        var result = await rig.Call("board.clearDone", new { ids = new[] { a.Id } });
        Assert.Equal(1, result["cleared"]!.GetValue<int>());
        Assert.True(Cleared(rig, a));
        Assert.False(Cleared(rig, b));
        Assert.Equal(1, rig.Changes);
    }

    // ------------------------------------------------------------------ refusals

    [Fact]
    public async Task Clear_BadParams_RefuseAndClearNothing()
    {
        await using var rig = await Rig.StartAsync();
        var a = rig.Done("payments", "Ada");
        var mark = Mark(await rig.List(new { }));

        // Both forms, neither, a filter that is not an object.
        Assert.Equal("bad_params", await rig.Refused("board.clearDone", new { ids = new[] { a.Id }, filter = new { upTo = mark } }));
        Assert.Equal("bad_params", await rig.Refused("board.clearDone", new { }));
        Assert.Equal("bad_params", await rig.Refused("board.clearDone", new { filter = "all" }));
        Assert.Equal("bad_params", await rig.Refused("board.clearDone", new { filter = new[] { 1 } }));
        // A missing or malformed upTo.
        Assert.Equal("bad_params", await rig.Refused("board.clearDone", new { filter = new { team = "payments" } }));
        Assert.Equal("bad_params", await rig.Refused("board.clearDone", new { filter = new { upTo = "" } }));
        Assert.Equal("bad_params", await rig.Refused("board.clearDone", new { filter = new { upTo = "not a mark" } }));
        Assert.Equal("bad_params", await rig.Refused("board.clearDone", new { filter = new { upTo = 7 } }));
        Assert.Equal("bad_params", await rig.Refused("board.clearDone", new { filter = new { upTo = "7" } }));
        Assert.Equal("bad_params", await rig.Refused("board.clearDone", new { filter = new { upTo = Convert.ToBase64String("done|x"u8.ToArray()) } }));
        // Texts that are not text.
        Assert.Equal("bad_params", await rig.Refused("board.clearDone", new { filter = new { upTo = mark, team = 5 } }));
        Assert.Equal("bad_params", await rig.Refused("board.clearDone", new { filter = new { upTo = mark, member = true } }));
        Assert.Equal("bad_params", await rig.Refused("board.clearDone", new { filter = new { upTo = mark, q = new[] { "a" } } }));
        // board.list refuses a filter that is not text.
        Assert.Equal("bad_params", await rig.Refused("board.list", new { doneMember = 5 }));
        Assert.Equal("bad_params", await rig.Refused("board.list", new { doneQ = new { } }));

        Assert.False(Cleared(rig, a));
        Assert.Equal(0, rig.Changes);
        // A mark of the older one-number form is no mark.
        Assert.Equal("bad_params", await rig.Refused("board.clearDone", new { filter = new { upTo = Convert.ToBase64String("done|5"u8.ToArray()) } }));
    }

    // ------------------------------------------------------------------ cards still to be rebuilt

    /// <summary>Makes a card look as if it was made before 0047 or imported so: its trail is kept, its time lines are gone, its rebuild is pending.</summary>
    private static void MakeOld(Rig rig, CardRow card)
    {
        using var c = new Microsoft.Data.Sqlite.SqliteConnection(rig.Db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM board_timeline WHERE card_id = $c; UPDATE board_cards SET timeline_rebuild = 1, timeline_rebuilt = 0, started_at = NULL WHERE id = $c;";
        cmd.Parameters.AddWithValue("$c", card.Id);
        cmd.ExecuteNonQuery();
    }

    private static CardRow OldDone(Rig rig, string team, string member, string title)
    {
        var card = rig.Done(team, member, title);
        rig.Store.AddTrail(card.Id, member, "handback", "finished");
        MakeOld(rig, card);
        return card;
    }

    [Fact]
    public async Task Clear_AtTheMarkOfAList_TakesTheCardsThatList_RebuiltToo_ShownOrBeyondTheCap()
    {
        await using var rig = await Rig.StartAsync();
        var olds = Enumerable.Range(0, 5).Select(i => OldDone(rig, "payments", "Ada", $"old {i}")).ToList();

        var list = await rig.List(new { team = "payments", doneLimit = 2 });
        Assert.Equal(5, Int(list, "doneTotal"));
        Assert.Equal(2, Ids(list).Count);

        Assert.Equal(5, await rig.Clear(new { team = "payments", upTo = Mark(list) }));
        Assert.All(olds, c => Assert.True(Cleared(rig, c)));
    }

    [Fact]
    public async Task Clear_AtTheMarkOfAList_WithAFilter_TakesTheMatchingCardsStillToBeRebuilt()
    {
        await using var rig = await Rig.StartAsync();
        var hit1 = OldDone(rig, "payments", "Ada", "Alpha needle");
        var hit2 = OldDone(rig, "payments", "Ada", "Beta needle");
        var miss = OldDone(rig, "payments", "Bob", "Gamma");

        var list = await rig.List(new { team = "payments", doneQ = "needle", doneLimit = 1 });
        Assert.Equal(2, Int(list, "doneTotal"));
        Assert.Equal(2, await rig.Clear(new { team = "payments", q = "needle", upTo = Mark(list) }));
        Assert.True(Cleared(rig, hit1));
        Assert.True(Cleared(rig, hit2));
        Assert.False(Cleared(rig, miss));
    }

    [Fact]
    public async Task Clear_LeavesACardThatArrivedAfterTheMark_EvenWithNoTimeLinesYet()
    {
        await using var rig = await Rig.StartAsync();
        var before = OldDone(rig, "payments", "Ada", "before");
        var mark = Mark(await rig.List(new { team = "payments" }));

        // A team import numbers its cards past the highest given out; a card from an older file has no lines and a pending rebuild.
        var after = OldDone(rig, "payments", "Ada", "after");
        Assert.True(after.Id > before.Id);

        Assert.Equal(1, await rig.Clear(new { team = "payments", upTo = mark }));
        Assert.True(Cleared(rig, before));
        Assert.False(Cleared(rig, after));
    }
}
