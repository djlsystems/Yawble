using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Concierge;
using Yawble.Core.Tests.Bus;

namespace Yawble.Core.Tests.Board;

/// <summary>
/// A backlog item says when it was dispatched and when it completed, in the computer's local time (New York here), also
/// when it completed under a deliverable other than the one it was dispatched as. Fakes only: a temp database whose bus
/// log is written by hand, a fixed clock, and a fixed zone.
/// </summary>
public class BacklogTimesTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly TempDb _db = new();
    private readonly Tick _clock = new();
    private BusEngine _bus = null!;
    private BoardStore _store = null!;
    private BoardService _board = null!;
    private ConciergeReadTools _tools = null!;
    private int _seq = 1000;

    private sealed class Tick : TimeProvider
    {
        public DateTimeOffset At = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => At;
    }

    public async ValueTask InitializeAsync()
    {
        _bus = new BusEngine(_db.OpenStore(), new UnavailableRunner(), new BusOptions { IdleOffer = false });
        await _bus.StartAsync(Ct);
        await _bus.CreateTeamAsync("alpha", "Manager", "claude", null, Ct);
        _store = new BoardStore(_db.ConnectionString, _clock);
        _board = new BoardService(_store, _bus);
        _tools = new ConciergeReadTools(_bus, (method, p, ct) => _board.DispatchAsync(method, p, ct), _db.ConnectionString, remote: false);
    }

    public async ValueTask DisposeAsync()
    {
        await _bus.DisposeAsync();
        _db.Dispose();
    }

    private static TimeZoneInfo NewYork()
    {
        foreach (var id in new[] { "America/New_York", "Eastern Standard Time" })
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (TimeZoneNotFoundException) { }
        }
        throw new InvalidOperationException("no New York zone on this computer");
    }

    private static DateTimeOffset At(string utc) => DateTimeOffset.Parse(utc, System.Globalization.CultureInfo.InvariantCulture);

    private void Log(string type, long deliverable, string utc)
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO messages (seq, type, payload, source, correlation_id, depth, occurred_at) VALUES ($s, $t, '{}', 'alpha/Manager', $c, 0, $at);";
        cmd.Parameters.AddWithValue("$s", ++_seq);
        cmd.Parameters.AddWithValue("$t", type);
        cmd.Parameters.AddWithValue("$c", deliverable);
        cmd.Parameters.AddWithValue("$at", At(utc).ToString("O"));
        cmd.ExecuteNonQuery();
    }

    private void Completed(long deliverable, string utc) => Log(MessageTypes.DeliverableCompleted, deliverable, utc);

    private void NewWork(long deliverable, string utc) => Log(MessageTypes.InstructionPrefix + "alpha/Ada", deliverable, utc);

    private ItemRow NewItem(string title = "Fix it")
    {
        _clock.At = At("2026-12-20T12:00:00Z");
        return _store.AddItem(title, "spec", "alpha", BacklogTypes.Fix);
    }

    private ItemRow Dispatch(ItemRow item, long deliverable, string utc)
    {
        _clock.At = At(utc);
        _store.AddDispatch(item.Id, "alpha", deliverable, "person");
        _store.SaveItem(_store.Item(item.Id)! with { State = "ready", DispatchedTeam = "alpha", DispatchedDeliverable = deliverable, DispatchedAt = _store.Now() });
        return _store.Item(item.Id)!;
    }

    private async Task<string> Item(ItemRow item) => await _tools.CallAsync("backlog_item", new JsonObject { ["item"] = item.Label }, Ct);

    private async Task<string> List() => await _tools.CallAsync("backlog_list", [], Ct);

    private async Task<JsonObject> Wire(ItemRow item) =>
        (await _board.DispatchAsync("backlog.item", new JsonObject { ["id"] = item.Id }, Ct))!.AsObject();

    private static readonly Regex RawUtc = new(@"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}|\d{2}:\d{2}(:\d{2})?(\.\d+)?(Z|\+00:00)\b| UTC\b", RegexOptions.CultureInvariant);

    [Theory]
    [InlineData("2026-12-24T22:14:00Z", "2026-12-25T00:30:00Z", "2026-12-24 17:14", "2026-12-24 19:30")] // evening: the UTC date is already the next day
    [InlineData("2026-12-25T05:05:00Z", "2026-12-25T05:40:00Z", "2026-12-25 00:05", "2026-12-25 00:40")] // just after local midnight
    [InlineData("2026-03-08T06:59:00Z", "2026-03-08T07:01:00Z", "2026-03-08 01:59", "2026-03-08 03:01")] // spring: 02:00 does not exist
    [InlineData("2026-11-01T05:30:00Z", "2026-11-01T06:45:00Z", "2026-11-01 01:30", "2026-11-01 01:45")] // autumn: 01:00 to 02:00 happens twice
    public async Task DispatchedAndCompleted_AreShownInLocalTime_WithTheZone_AroundMidnightAndClockChanges(string sent, string done, string sentLocal, string doneLocal)
    {
        var ny = NewYork();
        using var zone = ConciergeTime.Use(ny);
        var item = Dispatch(NewItem(), 100, sent);
        Completed(100, done);

        var detail = await Item(item);
        Assert.Contains($"Last dispatched {sentLocal} ({ny.Id})", detail);
        Assert.Contains($"Completed {doneLocal} ({ny.Id}) (deliverable 100)", detail);
        Assert.Contains($"completed {doneLocal} ({ny.Id})", detail.Split("Dispatch history")[1]);
        var list = await List();
        Assert.Contains($"dispatched to alpha (deliverable 100) on {sentLocal} ({ny.Id})", list);
        Assert.Contains($"completed {doneLocal} ({ny.Id}) (deliverable 100)", list);
        Assert.DoesNotMatch(RawUtc, detail);
        Assert.DoesNotMatch(RawUtc, list);

        // The wire stays UTC and carries the new fields.
        var wire = await Wire(item);
        Assert.Equal(At(done), DateTimeOffset.Parse(wire["completedAt"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(100, wire["completedDeliverable"]!.GetValue<long>());
        Assert.False(wire["completedElsewhere"]!.GetValue<bool>());
        Assert.Equal("completed", wire["dispatches"]![0]!["endedHow"]!.GetValue<string>());
    }

    [Fact]
    public async Task CompletedUnderAnotherDeliverable_ShowsItsTime_AndNamesTheDeliverable_EvenWhenTheBusListNeverHeardOfIt()
    {
        var ny = NewYork();
        using var zone = ConciergeTime.Use(ny);
        var item = Dispatch(NewItem(), 100, "2026-12-24T14:00:00Z");
        Log(MessageTypes.DeliverableClosed, 100, "2026-12-24T15:00:00Z");
        // The work was done by a card of the item in deliverable 200 (no team list shows it), which was declared complete.
        _store.AddCard("alpha", "Ada", item.Label, "Do it", "", "done", Lanes.Done, 200);
        Completed(200, "2026-12-24T15:39:00Z");

        var detail = await Item(item);
        Assert.Contains($"Completed 2026-12-24 10:39 ({ny.Id}) under deliverable 200 of alpha, not the one it was dispatched as", detail);
        Assert.Contains($"closed 2026-12-24 10:00 ({ny.Id})", detail);
        Assert.Contains($"- deliverable 200 of alpha, 1 card(s); completed 2026-12-24 10:39 ({ny.Id})", detail);
        Assert.Contains($"completed 2026-12-24 10:39 ({ny.Id}) under deliverable 200", await List());
        var wire = await Wire(item);
        Assert.True(wire["completedElsewhere"]!.GetValue<bool>());
        Assert.Equal(200, wire["completedDeliverable"]!.GetValue<long>());
        Assert.Equal("alpha", wire["completedTeam"]!.GetValue<string>());
        Assert.Equal("closed", wire["dispatches"]![0]!["endedHow"]!.GetValue<string>());
        Assert.Equal(200, wire["otherDeliverables"]![0]!["deliverable"]!.GetValue<long>());
    }

    [Theory]
    [InlineData("deliverable.closed")]
    [InlineData("deliverable.expired")]
    public async Task ClosedOrExpired_IsNotCompleted(string end)
    {
        using var zone = ConciergeTime.Use(NewYork());
        var item = Dispatch(NewItem(), 100, "2026-12-24T14:00:00Z");
        Log(end, 100, "2026-12-24T15:00:00Z");

        var detail = await Item(item);
        Assert.Contains("No completed deliverable is recorded for it.", detail);
        Assert.Contains(end.Split('.')[1] + " 2026-12-24 10:00", detail);
        Assert.DoesNotContain("completed 2026", await List());
        Assert.Null((await Wire(item))["completedAt"]);
    }

    [Fact]
    public async Task AnItemWithNewerOpenWork_SaysSo_AndIsNotShownAsSimplyCompleted()
    {
        var ny = NewYork();
        using var zone = ConciergeTime.Use(ny);
        var item = Dispatch(NewItem(), 100, "2026-12-24T14:00:00Z");
        Completed(100, "2026-12-24T15:00:00Z");
        item = Dispatch(item, 300, "2026-12-24T16:00:00Z");
        NewWork(300, "2026-12-24T16:05:00Z");

        var detail = await Item(item);
        Assert.Contains($"Completed 2026-12-24 10:00 ({ny.Id}) (deliverable 100); newer work is still open in deliverable 300 of alpha", detail);
        Assert.Contains("newer work is still open in deliverable 300 of alpha", await List());
        Assert.Equal(300, (await Wire(item))["openWorkDeliverable"]!.GetValue<long>());
    }

    [Fact]
    public async Task AnOlderDeliverableGivenNewWorkAfterTheCompletingOneEnded_IsNewerOpenWork()
    {
        var ny = NewYork();
        using var zone = ConciergeTime.Use(ny);
        var item = Dispatch(NewItem(), 100, "2026-12-24T14:00:00Z");
        item = Dispatch(item, 200, "2026-12-24T14:30:00Z");
        Completed(100, "2026-12-24T15:00:00Z");
        Completed(200, "2026-12-24T16:00:00Z");
        NewWork(100, "2026-12-24T17:00:00Z");

        var detail = await Item(item);
        Assert.Contains("newer work is still open in deliverable 100 of alpha", detail);
        Assert.Equal(100, (await Wire(item))["openWorkDeliverable"]!.GetValue<long>());
    }

    [Fact]
    public async Task AnOlderDeliverableGivenNewWorkBeforeTheCompletingOneEnded_IsNotNewerOpenWork()
    {
        using var zone = ConciergeTime.Use(NewYork());
        var item = Dispatch(NewItem(), 100, "2026-12-24T14:00:00Z");
        item = Dispatch(item, 200, "2026-12-24T14:30:00Z");
        Completed(100, "2026-12-24T15:00:00Z");
        NewWork(100, "2026-12-24T15:30:00Z");
        Completed(200, "2026-12-24T16:00:00Z");

        Assert.Null((await Wire(item))["openWorkDeliverable"]);
    }

    [Fact]
    public async Task ADeliverableReopenedAfterItsEnd_IsNotCompleted()
    {
        var ny = NewYork();
        using var zone = ConciergeTime.Use(ny);
        var item = Dispatch(NewItem(), 100, "2026-12-24T14:00:00Z");
        Completed(100, "2026-12-24T15:00:00Z");
        NewWork(100, "2026-12-24T17:00:00Z");

        var detail = await Item(item);
        Assert.Contains("No completed deliverable is recorded for it.", detail);
        Assert.Contains($"completed 2026-12-24 10:00 ({ny.Id}) (new work since: open again)", detail);
        Assert.Null((await Wire(item))["completedAt"]);
    }

    [Fact]
    public async Task AnItemMarkedImplementedByHand_WithNoCompletedDeliverable_ShowsNoMadeUpTime()
    {
        using var zone = ConciergeTime.Use(NewYork());
        var item = NewItem();
        _clock.At = At("2026-12-26T09:00:00Z");
        _store.SaveItem(_store.Item(item.Id)! with { State = "implemented" });

        var detail = await Item(item);
        Assert.Contains("[implemented]", detail);
        Assert.Contains("No completed deliverable is recorded for it.", detail);
        Assert.Contains("Never dispatched.", detail);
        Assert.DoesNotContain("Last dispatched", detail);
        Assert.DoesNotContain("completed 2026", await List());
        var wire = await Wire(item);
        Assert.Null(wire["completedAt"]);
        Assert.Null(wire["dispatchedAt"]);
    }

    [Fact]
    public async Task TheList_AnswersEveryItemsTimes_InOneRead()
    {
        using var zone = ConciergeTime.Use(NewYork());
        var one = Dispatch(NewItem("One"), 100, "2026-12-24T14:00:00Z");
        Completed(100, "2026-12-24T15:00:00Z");
        var two = Dispatch(NewItem("Two"), 110, "2026-12-24T14:10:00Z");
        var three = NewItem("Three");
        var four = Dispatch(NewItem("Four"), 120, "2026-12-24T14:20:00Z");
        _store.AddCard("alpha", "Ada", four.Label, "Do it", "", "done", Lanes.Done, 130);
        Completed(130, "2026-12-24T18:00:00Z");

        var list = (await _board.DispatchAsync("backlog.list", new JsonObject(), Ct))!.AsArray().OfType<JsonObject>().ToDictionary(o => o["id"]!.GetValue<long>());
        Assert.Equal(100, list[one.Id]["completedDeliverable"]!.GetValue<long>());
        Assert.Null(list[two.Id]["completedAt"]);
        Assert.Null(list[three.Id]["completedAt"]);
        Assert.Equal(130, list[four.Id]["completedDeliverable"]!.GetValue<long>());
        Assert.True(list[four.Id]["completedElsewhere"]!.GetValue<bool>());
    }

    [Fact]
    public void TheEndOfADeliverable_IsFoundWhateverItsPlaceInTheTeamsList()
    {
        for (var i = 0; i < 250; i++) Log(MessageTypes.InstructionPrefix + "alpha/Ada", 5000 + i, "2026-12-24T10:00:00Z");
        Completed(5000, "2026-12-24T11:00:00Z");
        var ends = _store.EndsOf([5000, 5249]);
        Assert.Equal("completed", ends[5000].How);
        Assert.False(ends[5000].Reopened);
        Assert.False(ends.ContainsKey(5249));
    }
}
