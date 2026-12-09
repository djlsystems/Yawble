using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Board;

/// <summary>
/// board.list read in SQL: the default (the board's poll) leaves cleared cards out and caps Done to its newest
/// doneLimit, with clearedCount, doneTotal and doneMore; { cleared: true } pages the cleared cards newest first with a
/// cursor and a search; { includeCleared: true } still answers every card. Edge inputs: doneLimit and limit at 0,
/// negative, fractional, text and too large; a cursor that is not one; search text holding % _ and \.
/// </summary>
public class BoardListPagingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 3, 1, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Rig : IAsyncDisposable
    {
        public TempDb Db { get; } = new();
        public Clock Clock { get; } = new();
        public BusEngine Bus { get; private set; } = null!;
        public BoardStore Store { get; private set; } = null!;
        public BoardService Service { get; private set; } = null!;
        private int _minute;

        public static async Task<Rig> StartAsync()
        {
            var rig = new Rig();
            rig.Bus = new BusEngine(rig.Db.OpenStore(), new UnavailableRunner());
            await rig.Bus.StartAsync(Ct);
            await rig.Bus.CreateTeamAsync("payments", "Manager", "claude", null, Ct);
            await rig.Bus.CreateTeamAsync("billing", "Manager", "claude", null, Ct);
            rig.Store = new BoardStore(rig.Db.ConnectionString, rig.Clock);
            rig.Service = new BoardService(rig.Store, rig.Bus);
            return rig;
        }

        /// <summary>A card updated a minute after the one before, so their order is known.</summary>
        public CardRow Card(string team, string lane, string? title = null, string body = "")
        {
            var at = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(++_minute).ToString("O", CultureInfo.InvariantCulture);
            return Store.AddCard(team, null, null, title ?? $"{team} {lane} {_minute}", body, lane == Lanes.Done ? "done" : "queued", lane, null, at);
        }

        /// <summary>Clears the cards a minute after the clock's last clear: one batch shares its cleared time.</summary>
        public void Clear(params CardRow[] cards)
        {
            Clock.Now = Clock.Now.AddMinutes(1);
            Assert.Equal(cards.Length, Store.ClearDone(cards.Select(c => c.Id)));
        }

        public async Task<JsonObject> Call(object p) =>
            (await Service.DispatchAsync("board.list", JsonSerializer.SerializeToNode(p)!.AsObject(), Ct))!.AsObject();

        public async Task<string> Refused(object p) =>
            (await Assert.ThrowsAsync<RpcException>(() => Call(p))).Code;

        public async ValueTask DisposeAsync()
        {
            await Bus.DisposeAsync();
            Db.Dispose();
        }
    }

    private static List<long> Ids(JsonObject list) => [.. list["cards"]!.AsArray().Select(c => c!["id"]!.GetValue<long>())];

    private static int Int(JsonObject o, string key) => o[key]!.GetValue<int>();

    // ------------------------------------------------------------------ the default list

    [Fact]
    public async Task Default_LeavesClearedCardsOut_WithClearedCountDoneTotalAndDoneMore()
    {
        await using var rig = await Rig.StartAsync();
        var payTodo = rig.Card("payments", Lanes.Todo);
        var payDone = rig.Card("payments", Lanes.Done);
        var payGone = rig.Card("payments", Lanes.Done);
        var payBlocked = rig.Card("payments", Lanes.NeedsYou);
        var billDone = rig.Card("billing", Lanes.Done);
        var billGone = rig.Card("billing", Lanes.Done);
        var billRunning = rig.Card("billing", Lanes.InProgress);
        rig.Clear(payGone, billGone);

        var all = await rig.Call(new { });
        Assert.Equal([billRunning.Id, billDone.Id, payBlocked.Id, payDone.Id, payTodo.Id], Ids(all)); // newest first
        Assert.Equal(2, Int(all, "clearedCount"));
        Assert.Equal(2, Int(all, "doneTotal"));
        Assert.False(all["doneMore"]!.GetValue<bool>());
        Assert.Equal(4, all["lanes"]!.AsArray().Count);
        Assert.Equal(2, all["teams"]!.AsArray().Count);
        Assert.All(all["cards"]!.AsArray(), c => Assert.Null(c!["clearedAt"]));

        var pay = await rig.Call(new { team = "PAYMENTS" });
        Assert.Equal([payBlocked.Id, payDone.Id, payTodo.Id], Ids(pay));
        Assert.Equal(1, Int(pay, "clearedCount"));
        Assert.Equal(1, Int(pay, "doneTotal"));

        var none = await rig.Call(new { team = "nobody" });
        Assert.Empty(Ids(none));
        Assert.Equal(0, Int(none, "clearedCount"));
        Assert.Equal(0, Int(none, "doneTotal"));
    }

    [Fact]
    public async Task Done_IsCappedToItsNewest_AndDoneLimitRaisesOrLowersTheCap()
    {
        await using var rig = await Rig.StartAsync();
        var done = Enumerable.Range(0, 5).Select(_ => rig.Card("payments", Lanes.Done)).ToList();
        var todo = rig.Card("payments", Lanes.Todo); // newer than every Done card
        var oldTodo = rig.Card("billing", Lanes.Todo);
        rig.Store.Save(rig.Store.Card(oldTodo.Id)!, at: "2025-01-01T00:00:00.0000000+00:00"); // older than every Done card

        var two = await rig.Call(new { doneLimit = 2 });
        Assert.Equal([todo.Id, done[4].Id, done[3].Id, oldTodo.Id], Ids(two));
        Assert.Equal(5, Int(two, "doneTotal"));
        Assert.True(two["doneMore"]!.GetValue<bool>());

        var five = await rig.Call(new { doneLimit = 5 });
        Assert.Equal(7, Ids(five).Count);
        Assert.False(five["doneMore"]!.GetValue<bool>());

        var zero = await rig.Call(new { doneLimit = 0 });
        Assert.Equal([todo.Id, oldTodo.Id], Ids(zero));
        Assert.True(zero["doneMore"]!.GetValue<bool>());

        // Larger than anything: every card; a null is unset (the default cap).
        Assert.Equal(7, Ids(await rig.Call(JsonNode.Parse("""{"doneLimit": 1e30}""")!)).Count);
        Assert.Equal(7, Ids(await rig.Call(JsonNode.Parse("""{"doneLimit": 9223372036854775807}""")!)).Count);
        Assert.Equal(7, Ids(await rig.Call(JsonNode.Parse("""{"doneLimit": null}""")!)).Count);
        Assert.Equal(5, Ids(await rig.Call(new { doneLimit = 3.0 })).Count); // a whole number written with .0 counts

        Assert.Equal("bad_params", await rig.Refused(new { doneLimit = -1 }));
        Assert.Equal("bad_params", await rig.Refused(new { doneLimit = 1.5 }));
        Assert.Equal("bad_params", await rig.Refused(new { doneLimit = "2" }));
        Assert.Equal("bad_params", await rig.Refused(JsonNode.Parse("""{"doneLimit": -1e30}""")!));
    }

    [Fact]
    public async Task Done_DefaultCapIs200_TheNewest()
    {
        await using var rig = await Rig.StartAsync();
        var done = Enumerable.Range(0, BoardStore.DefaultDoneLimit + 3).Select(_ => rig.Card("billing", Lanes.Done)).ToList();

        var list = await rig.Call(new { });
        Assert.Equal(done.AsEnumerable().Reverse().Take(200).Select(c => c.Id), Ids(list));
        Assert.Equal(203, Int(list, "doneTotal"));
        Assert.True(list["doneMore"]!.GetValue<bool>());
    }

    [Fact]
    public async Task IncludeCleared_StillAnswersEveryCard()
    {
        await using var rig = await Rig.StartAsync();
        var shown = rig.Card("payments", Lanes.Done);
        var gone = rig.Card("payments", Lanes.Done);
        var todo = rig.Card("billing", Lanes.Todo);
        rig.Clear(gone);

        var all = await rig.Call(new { includeCleared = true });
        Assert.Equal([todo.Id, gone.Id, shown.Id], Ids(all));
        Assert.NotNull(all["cards"]![1]!["clearedAt"]);
        Assert.Equal(1, Int(all, "clearedCount"));
        Assert.Equal([gone.Id, shown.Id], Ids(await rig.Call(new { includeCleared = true, team = "payments" })));
    }

    [Fact]
    public async Task EachCardsTrailRetriesAndHosts_AreReadForTheWholeList_InAFixedNumberOfStatements()
    {
        await using var rig = await Rig.StartAsync();
        var a = rig.Card("payments", Lanes.Todo);
        var b = rig.Card("payments", Lanes.Done);
        rig.Store.AddTrail(a.Id, "manager", "comment", "one");
        rig.Store.AddTrail(a.Id, "manager", "comment", "two");
        rig.Store.AddRetry(b.Id, 77, "2026-01-02T00:00:00.0000000+00:00");
        rig.Store.AddRetry(b.Id, 76, "2026-01-01T00:00:00.0000000+00:00");
        rig.Store.SetHosts(a.Id, ["b.example", "a.example"]);

        var cards = (await rig.Call(new { }))["cards"]!.AsArray().ToDictionary(c => c!["id"]!.GetValue<long>(), c => c!.AsObject());
        Assert.Equal(2, cards[a.Id]["trailCount"]!.GetValue<int>());
        Assert.Equal(0, cards[b.Id]["trailCount"]!.GetValue<int>());
        Assert.Equal([76L, 77L], cards[b.Id]["retries"]!.AsArray().Select(r => r!["deliverable"]!.GetValue<long>()));
        Assert.Empty(cards[a.Id]["retries"]!.AsArray());
        Assert.Equal(["b.example", "a.example"], cards[a.Id]["hosts"]!.AsArray().Select(h => h!.GetValue<string>()));
        Assert.Empty(cards[b.Id]["hosts"]!.AsArray());
        Assert.NotNull(cards[a.Id]["time"]);

        // The board's statements do not grow with its cards.
        var before = rig.Store.Queries;
        await rig.Call(new { });
        var few = rig.Store.Queries - before;
        for (var i = 0; i < 30; i++) rig.Card(i % 2 == 0 ? "payments" : "billing", i % 3 == 0 ? Lanes.Done : Lanes.Todo);
        before = rig.Store.Queries;
        await rig.Call(new { });
        Assert.Equal(few, rig.Store.Queries - before);
    }

    // ------------------------------------------------------------------ cleared pages

    [Fact]
    public async Task ClearedPages_NewestClearedFirstThenById_UntilTheCursorStops()
    {
        await using var rig = await Rig.StartAsync();
        var c = Enumerable.Range(0, 7).Select(_ => rig.Card("payments", Lanes.Done)).ToList();
        rig.Clear(c[0], c[1], c[2]);     // first batch: one cleared time
        rig.Clear(c[5]);
        rig.Clear(c[3], c[4], c[6]);     // newest batch
        var other = rig.Card("billing", Lanes.Done);
        rig.Clear(other);

        var first = await rig.Call(new { cleared = true, team = "payments", limit = 3 });
        Assert.Equal([c[6].Id, c[4].Id, c[3].Id], Ids(first));
        Assert.Equal(7, Int(first, "clearedCount"));
        var second = await rig.Call(new { cleared = true, team = "payments", limit = 3, before = first["next"]!.GetValue<string>() });
        Assert.Equal([c[5].Id, c[2].Id, c[1].Id], Ids(second));
        var last = await rig.Call(new { cleared = true, team = "payments", limit = 3, before = second["next"]!.GetValue<string>() });
        Assert.Equal([c[0].Id], Ids(last));
        Assert.Null(last["next"]);
        Assert.Equal(["cards", "clearedCount", "next"], last.Select(kv => kv.Key).Order());

        // A page that ends exactly at the last card says so: no empty page after it.
        var six = await rig.Call(new { cleared = true, team = "payments", limit = 6, before = first["next"]!.GetValue<string>() });
        Assert.Equal(4, Ids(six).Count);
        Assert.Null(six["next"]);
        var exact = await rig.Call(new { cleared = true, team = "payments", limit = 7 });
        Assert.Equal(7, Ids(exact).Count);
        Assert.Null(exact["next"]);

        // Every team; default size 50; a size above 200 is held to 200.
        var everyone = await rig.Call(new { cleared = true });
        Assert.Equal(other.Id, Ids(everyone)[0]);
        Assert.Equal(8, Ids(everyone).Count);
        Assert.Equal(8, Int(everyone, "clearedCount"));
        Assert.Equal(8, Ids(await rig.Call(new { cleared = true, limit = 100000 })).Count);
        Assert.Equal(8, Ids(await rig.Call(JsonNode.Parse("""{"cleared": true, "limit": 1e30}""")!)).Count);
        Assert.Equal(8, Ids(await rig.Call(new { cleared = true, before = "  " })).Count); // blank: from the start
        Assert.All(everyone["cards"]!.AsArray(), card => Assert.NotNull(card!["clearedAt"]));
    }

    [Fact]
    public async Task ClearedPages_TheDefaultSizeIs50_AndOnlyTheMaxIsServed()
    {
        await using var rig = await Rig.StartAsync();
        var cards = Enumerable.Range(0, 205).Select(_ => rig.Card("billing", Lanes.Done)).ToArray();
        rig.Clear(cards);

        var first = await rig.Call(new { cleared = true });
        Assert.Equal(50, Ids(first).Count);
        Assert.NotNull(first["next"]);
        var big = await rig.Call(new { cleared = true, limit = 201 });
        Assert.Equal(BoardStore.MaxClearedPage, Ids(big).Count);
        Assert.Equal(cards.Reverse().Take(200).Select(c => c.Id), Ids(big));
        var rest = await rig.Call(new { cleared = true, limit = 200, before = big["next"]!.GetValue<string>() });
        Assert.Equal(cards.Take(5).Reverse().Select(c => c.Id), Ids(rest));
        Assert.Null(rest["next"]);
    }

    [Fact]
    public async Task ClearedPages_SearchTitleOrBody_AnyCase_WithLikeCharactersTakenAsThemselves()
    {
        await using var rig = await Rig.StartAsync();
        var title = rig.Card("payments", Lanes.Done, "Fix the Login form");
        var body = rig.Card("payments", Lanes.Done, "Other", "the LOGIN page broke");
        var percent = rig.Card("payments", Lanes.Done, "Up 100% of runs");
        var underscore = rig.Card("payments", Lanes.Done, "rename snake_case");
        var backslash = rig.Card("payments", Lanes.Done, @"C:\temp path");
        var plain = rig.Card("payments", Lanes.Done, "1000 runs snakeXcase");
        var billing = rig.Card("billing", Lanes.Done, "login for billing");
        var notCleared = rig.Card("payments", Lanes.Done, "login still shown");
        rig.Clear(title, body, percent, underscore, backslash, plain, billing);

        async Task<List<long>> Search(string q, string? team = "payments") =>
            Ids(await rig.Call(team is null ? new { cleared = true, q } : (object)new { cleared = true, q, team }));

        Assert.Equal([body.Id, title.Id], await Search("login"));
        Assert.Equal([billing.Id, body.Id, title.Id], await Search(" LoGiN ", team: null));
        Assert.Equal([percent.Id], await Search("%"));
        Assert.Equal([percent.Id], await Search("0%"));
        Assert.Equal([underscore.Id], await Search("_"));
        Assert.Equal([backslash.Id], await Search(@"\"));
        Assert.Empty(await Search("nothing like it"));
        Assert.DoesNotContain(notCleared.Id, await Search("login", team: null));

        // The count is every cleared card of the filter, not the search's.
        Assert.Equal(6, Int(await rig.Call(new { cleared = true, team = "payments", q = "login" }), "clearedCount"));
        // A search pages like the list.
        var one = await rig.Call(new { cleared = true, q = "login", limit = 1 });
        Assert.Equal([billing.Id], Ids(one));
        var two = await rig.Call(new { cleared = true, q = "login", limit = 1, before = one["next"]!.GetValue<string>() });
        Assert.Equal([body.Id], Ids(two));
    }

    [Fact]
    public async Task ClearedPages_RefuseABadCursorOrSize()
    {
        await using var rig = await Rig.StartAsync();
        Assert.Equal("bad_params", await rig.Refused(new { cleared = true, before = "not a cursor!" }));
        Assert.Equal("bad_params", await rig.Refused(new { cleared = true, before = 12 }));
        Assert.Equal("bad_params", await rig.Refused(new { cleared = true, before = Convert.ToBase64String("no bar"u8.ToArray()) }));
        Assert.Equal("bad_params", await rig.Refused(new { cleared = true, limit = 0 }));
        Assert.Equal("bad_params", await rig.Refused(new { cleared = true, limit = -5 }));
        Assert.Equal("bad_params", await rig.Refused(new { cleared = true, limit = 2.5 }));
        Assert.Equal("bad_params", await rig.Refused(new { cleared = true, limit = "10" }));
    }

    [Fact]
    public void TheCursor_RoundTrips_AndIsNotPlainText()
    {
        var cursor = new ClearedCursor("2026-03-01T09:01:00.0000000+00:00", 4242);
        var text = cursor.ToText();
        Assert.DoesNotContain("4242", text);
        Assert.Equal(cursor, ClearedCursor.Parse(text));
        Assert.Null(ClearedCursor.Parse(""));
        foreach (var bad in new[] { "x|0", "x|-1", "x|", "|5", "x|1.5", "x|99999999999999999999" })
            Assert.Null(ClearedCursor.Parse(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(bad))));
        Assert.Equal(@"100\%\_a\\b", BoardStore.EscapeLike(@"100%_a\b"));
    }

    // ------------------------------------------------------------------ 20,000 cards

    [Fact]
    public async Task TwentyThousandCards_TheDefaultListIsFast_AndReadsNoClearedCardsRow()
    {
        await using var rig = await Rig.StartAsync();
        using (var c = new SqliteConnection(rig.Db.ConnectionString))
        {
            c.Open();
            using var tx = c.BeginTransaction();
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            // 50 To Do, 250 uncleared Done, 19,700 cleared Done; every card with a 1,500 character body.
            cmd.CommandText = """
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 20000)
                INSERT INTO board_cards (team, title, body, status, lane, created_at, updated_at, cleared_at)
                SELECT CASE i % 2 WHEN 0 THEN 'payments' ELSE 'billing' END,
                       'card ' || i,
                       replace(hex(zeroblob(750)), '0', 'b'),
                       CASE WHEN i <= 50 THEN 'queued' ELSE 'done' END,
                       CASE WHEN i <= 50 THEN 'todo' ELSE 'done' END,
                       strftime('%Y-%m-%dT%H:%M:%S', '2026-01-01', '+' || i || ' seconds') || '.0000000+00:00',
                       strftime('%Y-%m-%dT%H:%M:%S', '2026-01-01', '+' || (20000 - i) || ' seconds') || '.0000000+00:00',
                       CASE WHEN i > 300 THEN strftime('%Y-%m-%dT%H:%M:%S', '2026-02-01', '+' || i || ' seconds') || '.0000000+00:00' END
                  FROM n;
                """;
            Assert.Equal(20000, cmd.ExecuteNonQuery());
            tx.Commit();
            using var analyze = c.CreateCommand();
            analyze.CommandText = "ANALYZE;"; // as the app's PRAGMA optimize leaves it
            analyze.ExecuteNonQuery();
        }

        await rig.Call(new { }); // warm: the first call's one-off costs (JIT, the projector's catch-up)
        var clock = Stopwatch.StartNew();
        var list = await rig.Call(new { });
        clock.Stop();

        Assert.Equal(250, Ids(list).Count);                       // 50 To Do + the newest 200 Done
        Assert.Equal(250, Int(list, "doneTotal"));
        Assert.True(list["doneMore"]!.GetValue<bool>());
        Assert.Equal(19700, Int(list, "clearedCount"));
        Assert.All(list["cards"]!.AsArray(), card => Assert.Null(card!["clearedAt"]));
        Assert.True(clock.ElapsedMilliseconds < 500, $"board.list took {clock.ElapsedMilliseconds} ms");

        var team = await rig.Call(new { team = "payments" });
        Assert.Equal(150, Ids(team).Count);                       // 25 To Do + its 125 uncleared Done (under the cap)
        Assert.Equal(125, Int(team, "doneTotal"));
        Assert.False(team["doneMore"]!.GetValue<bool>());
        Assert.Equal(9850, Int(team, "clearedCount"));

        // Which cards and how many come from the index alone: no cleared card's row (or body) is read.
        foreach (var who in new string?[] { null, "payments" })
        {
            AssertIndexOnly(rig.Db.ConnectionString, BoardStore.ShownCardsSql(who), who, rowLookups: true);
            AssertIndexOnly(rig.Db.ConnectionString, BoardStore.DoneTotalSql(who), who, rowLookups: false);
            AssertIndexOnly(rig.Db.ConnectionString, BoardStore.ClearedCountSql(who), who, rowLookups: false);
        }
    }

    /// <summary>
    /// The query's plan reads board_cards only through the covering lane index, and (when <paramref name="rowLookups"/>)
    /// by id for the cards it answers; never a scan of the table or a search through another index.
    /// </summary>
    private static void AssertIndexOnly(string cs, string sql, string? team, bool rowLookups)
    {
        using var c = new SqliteConnection(cs);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "EXPLAIN QUERY PLAN " + sql;
        cmd.Parameters.AddWithValue("$n", 200);
        if (team is not null) cmd.Parameters.AddWithValue("$t", team);
        var plan = new List<string>();
        using (var r = cmd.ExecuteReader()) while (r.Read()) plan.Add(r.GetString(3));
        var text = string.Join(" | ", plan);
        var onCards = plan.Where(l => System.Text.RegularExpressions.Regex.IsMatch(l, @"^(SCAN|SEARCH) board_cards\b")).ToList();
        Assert.NotEmpty(onCards);
        foreach (var line in onCards)
            Assert.True(line.Contains("USING COVERING INDEX ix_board_cards_lane_cleared", StringComparison.Ordinal)
                        || (rowLookups && line.StartsWith("SEARCH board_cards USING INTEGER PRIMARY KEY", StringComparison.Ordinal)),
                $"{sql}\nplan: {text}");
    }
}
