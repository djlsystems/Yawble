using System.Text.Json;
using Xunit;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Triggers;

namespace Yawble.Core.Tests.Board;

/// <summary>
/// A member's run that ends still queued for the heavy-work lease, without a hand-back, puts its work back on the member's
/// queue: the card stays queued in its working lane (never Done), and the wait until the member's next run in the
/// deliverable starts is Waiting for a slot, on the card and on a card-less member's row. Hand-made messages and a temp
/// board database only.
/// </summary>
public class PutBackCardTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 9, 0, 0, TimeSpan.Zero);
    private long _seq = 900;

    private Message M(string type, object payload, string source, long deliverable, int minute) =>
        new(++_seq, type, JsonSerializer.Serialize(payload), source, deliverable, null, 0, T0.AddMinutes(minute));

    private Message Tell(string member, string text, long deliverable, int minute) =>
        M(MessageTypes.InstructionPrefix + "web/" + member, new { text }, MessageTypes.PersonSource, deliverable, minute);

    /// <summary>A run's end as the bus writes it when the run ended queued for the lease (its lease wait so far as a hold).</summary>
    private Message PutBackEnd(string member, long deliverable, long requeued, int waitFrom, int minute) =>
        M(MessageTypes.Completed, new Dictionary<string, object?>
        {
            ["runId"] = 1, ["items"] = 1, ["handedBack"] = false,
            ["activity"] = new { stalls = Array.Empty<object>(), holds = new[] { new { start = Iso(waitFrom), end = Iso(minute) } } },
            [WakeManagerPolicy.NotWokenField] = WakeManagerPolicy.QueuedForLease,
            [WakeManagerPolicy.RequeuedField] = new[] { requeued },
        }, "web/" + member, deliverable, minute);

    private static string Iso(int minute) => TimelineCalculator.Iso(T0.AddMinutes(minute));

    private static Dictionary<string, long> Sums(IEnumerable<TimeBand> bands)
    {
        var sums = new Dictionary<string, long>();
        foreach (var b in bands) sums[b.Category] = sums.GetValueOrDefault(b.Category) + (long)(b.End - b.Start).TotalMinutes;
        return sums;
    }

    [Theory]
    [InlineData(false, Lanes.Todo)]
    [InlineData(true, Lanes.InProgress)]
    public void ARunEndedQueuedForTheLease_LeavesTheCardQueued_InItsWorkingLane(bool reportedProgress, string lane)
    {
        using var db = new TempDb().WithTeams("web");
        var store = new BoardStore(db.ConnectionString);
        var p = new BoardProjector(store);
        var tell = Tell("Cy", "build the image", 60, 0);
        p.Apply(tell);
        if (reportedProgress) p.Apply(M(MessageTypes.Progress, new { status = "building" }, "web/Cy", 60, 1));

        p.Apply(PutBackEnd("Cy", 60, tell.Seq, 1, 8));

        var card = store.CardOf("web", "Cy", 60)!;
        Assert.Equal(("queued", lane, false), (card.Status, card.Lane, card.Placed));
        Assert.Contains(store.Trail(card.Id), t => t.Kind == "run ended" && t.Text.Contains("waits for the heavy-work lease", StringComparison.Ordinal));
    }

    [Fact]
    public void ARunEndedWithoutAPutBack_StillPutsTheCardInDone()
    {
        using var db = new TempDb().WithTeams("web");
        var store = new BoardStore(db.ConnectionString);
        var p = new BoardProjector(store);
        p.Apply(Tell("Cy", "build the image", 61, 0));

        p.Apply(M(MessageTypes.Completed, new { runId = 1, items = 1, handedBack = false }, "web/Cy", 61, 8));

        var card = store.CardOf("web", "Cy", 61)!;
        Assert.Equal(("completed", Lanes.Done), (card.Status, card.Lane));
        Assert.DoesNotContain(store.Timeline(card.Id), l => l.Kind == "hold" && l.Until is null);
    }

    [Fact]
    public void ThePutBackWait_IsWaitingForASlot_UntilTheNextRunStarts_ThenAgentWorking()
    {
        using var db = new TempDb().WithTeams("web");
        var store = new BoardStore(db.ConnectionString);
        var p = new BoardProjector(store);
        var timeline = new BoardTimeline(store);
        var tell = Tell("Cy", "build the image", 62, 0);
        p.Apply(tell);
        p.Apply(PutBackEnd("Cy", 62, tell.Seq, 0, 8));
        var card = store.CardOf("web", "Cy", 62)!;
        RunSpan first = new("Cy", T0, T0, T0.AddMinutes(8));

        // 09:12, waiting: no run of hers since; the lease wait goes on to now.
        var waiting = timeline.OfCard(card, [], T0.AddMinutes(12), [first]);
        Assert.True(waiting.Time.Open);
        Assert.Equal(new Dictionary<string, long> { [TimeCategories.WaitingForSlot] = 12 }, Sums(waiting.Bands));

        // 09:14, her put-back run started at 09:12 and works: the wait ends at its start.
        RunSpan second = new("Cy", T0.AddMinutes(12), T0.AddMinutes(12), null);
        var working = timeline.OfCard(card, [], T0.AddMinutes(14), [first, second]);
        Assert.Equal(new Dictionary<string, long> { [TimeCategories.WaitingForSlot] = 12, [TimeCategories.AgentWorking] = 2 }, Sums(working.Bands));

        // A run of another member does not end her wait.
        RunSpan other = new("Ben", T0.AddMinutes(10), T0.AddMinutes(10), null);
        var stillWaiting = timeline.OfCard(card, [], T0.AddMinutes(12), [first, other]);
        Assert.Equal(new Dictionary<string, long> { [TimeCategories.WaitingForSlot] = 12 }, Sums(stillWaiting.Bands));
    }

    [Fact]
    public void ACardLessPutBackWait_IsWaitingForASlot_OnTheMembersRow()
    {
        var t = T0;
        var row = TimelineCalculator.Loose(new LooseInput("Cy",
            [new RunSpan("Cy", t, t, t.AddMinutes(8)), new RunSpan("Cy", t.AddMinutes(12), t.AddMinutes(12), null)],
            [], [new ActivitySpan(t, t.AddMinutes(8))], [], [], [], [new ActivitySpan(t.AddMinutes(8), t.AddMinutes(12))]), t.AddMinutes(14));
        Assert.Equal(new Dictionary<string, long> { [TimeCategories.WaitingForSlot] = 12, [TimeCategories.AgentWorking] = 2 }, Sums(row));
    }
}
