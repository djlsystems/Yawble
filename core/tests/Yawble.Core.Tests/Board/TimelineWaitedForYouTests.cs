using System.Text.Json;
using Microsoft.Data.Sqlite;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Xunit;
using static Yawble.Core.Tests.Board.TimelineCalculatorTests;
using C = Yawble.Core.Board.TimeCategories;

namespace Yawble.Core.Tests.Board;

/// <summary>
/// How long a deliverable waited for the person: the time a question, a request or a blocked report was open, and how much
/// of it is Waiting on you (nothing above Waiting on a teammate went on). Fixed times only.
/// </summary>
public class TimelineWaitedForYouTests
{
    private const long Id = 5;
    private long _seq = 100;

    private static long Min(double minutes) => (long)TimeSpan.FromMinutes(minutes).TotalMilliseconds;

    private static long Share(TimeSummary t, string category) => t.Breakdown.FirstOrDefault(b => b.Category == category)?.Ms ?? 0;

    private static ActivitySpan Span(string from, string to) => new(At(from), At(to));

    private static CardTimeline Card(string category, string now, params RunSpan[] runs) => TimelineCalculator.Card(new CardTimelineInput(
        1, "Ada", "a card", At("08:00"), At("08:00"), null, null, false, [new TimelineState(At("08:00"), category, false, "Ada")], [], [], runs, []), At(now));

    private static TimeSummary Time(string now, IReadOnlyList<ActivitySpan>? asked, IReadOnlyList<CardTimeline>? cards = null,
        IReadOnlyList<DeliverableEnd>? ends = null, IReadOnlyList<HostRunSpan>? hostRuns = null)
    {
        var t = TimelineCalculator.Deliverable(new DeliverableTimelineInput(Id, At("08:00"), ends ?? [], cards ?? [], [], hostRuns, asked), At(now)).Time;
        Assert.Equal(t.OverallMs, t.Breakdown.Sum(b => b.Ms));
        return t;
    }

    // ---------------------------------------------------------------- the arithmetic

    [Theory]
    [InlineData(C.WaitingOnTeammate)]
    [InlineData(C.Blocked)]
    [InlineData(C.Scheduled)]
    [InlineData(C.NotStarted)]
    [InlineData(C.Idle)]
    public void ARequestOpen13Hours_WithNothingElseGoing_IsAllWaitingOnYou(string otherwise)
    {
        var t = Time("22:00", [Span("08:30", "21:30")], [Card(otherwise, "22:00")]);
        Assert.Equal(new WaitedForYou(Min(780), Min(780)), t.WaitedForYou);
        Assert.Equal(Min(780), Share(t, C.WaitingOnYou));
        Assert.Equal(Min(60), Share(t, otherwise));
        Assert.Equal("Waited for the person: 13 h 0 m, stood still for 13 h 0 m of it", t.WaitedForYou!.Text);
        Assert.Contains("; " + t.WaitedForYou.Text, BoardTimeline.Describe(t));
        var json = t.ToJson()["waitedForYou"]!.AsObject();
        Assert.Equal(["ms", "stoodStillMs"], json.Select(p => p.Key));
        Assert.Equal((Min(780), Min(780)), (json["ms"]!.GetValue<long>(), json["stoodStillMs"]!.GetValue<long>()));
    }

    [Fact]
    public void WhileAMemberWorksAllAlong_TheTimeCounts_AndNothingStoodStill()
    {
        var t = Time("12:00", [Span("09:00", "11:00")], [Card(C.Blocked, "12:00", new RunSpan("Ada", At("08:00"), At("08:00"), null))]);
        Assert.Equal(new WaitedForYou(Min(120), 0), t.WaitedForYou);
        Assert.Equal(Min(240), Share(t, C.AgentWorking));
        Assert.Equal(0, Share(t, C.WaitingOnYou));
    }

    [Theory]
    [InlineData(C.Stalled)]
    [InlineData(C.WaitingForSlot)]
    public void StalledAndSlotTime_StayWhatTheyAre(string category)
    {
        ActivitySpan[] all = [Span("08:00", "12:00")];
        var card = TimelineCalculator.Card(new CardTimelineInput(1, "Ada", "a card", At("08:00"), At("08:00"), null, null, false,
            [new TimelineState(At("08:00"), C.Blocked, false, "Ada")], category == C.Stalled ? all : [], category == C.Stalled ? [] : all, [], []), At("12:00"));
        var t = Time("12:00", [Span("09:00", "11:00")], [card]);
        Assert.Equal(new WaitedForYou(Min(120), 0), t.WaitedForYou);
        Assert.Equal(Min(240), Share(t, category));
    }

    [Fact]
    public void OverlappingAsksCountOnce()
    {
        var t = Time("14:00", [Span("09:00", "11:00"), Span("10:00", "12:00"), Span("10:15", "10:30"), Span("13:00", "13:30")]);
        Assert.Equal(new WaitedForYou(Min(210), Min(210)), t.WaitedForYou);
        // The same under work, where the asks are added up apart from the breakdown.
        var working = Time("14:00", [Span("09:00", "11:00"), Span("10:00", "12:00"), Span("10:15", "10:30"), Span("13:00", "13:30")],
            [Card(C.Blocked, "14:00", new RunSpan("Ada", At("08:00"), At("08:00"), null))]);
        Assert.Equal(new WaitedForYou(Min(210), 0), working.WaitedForYou);
    }

    [Fact]
    public void AHostRunGoingMeanwhile_StaysWaitingOnAHostRun()
    {
        var t = Time("12:00", [Span("09:00", "11:00")], hostRuns: [new HostRunSpan(59, "test-ref", At("09:30"), At("10:30"))]);
        Assert.Equal(new WaitedForYou(Min(120), Min(60)), t.WaitedForYou);
        Assert.Equal(Min(60), Share(t, C.WaitingOnHostRun));
        Assert.Equal(Min(60), t.HostRunWait!.Ms);
    }

    [Fact]
    public void TheDeliverablesEndCutsTheWait_AndAnAskMadeAfterItIsNoneOfItsTime()
    {
        DeliverableEnd[] ended = [new DeliverableEnd(At("10:00"), "closed")];
        Assert.Equal(new WaitedForYou(Min(60), Min(60)), Time("20:00", [Span("09:00", "20:00")], ends: ended).WaitedForYou);
        Assert.Null(Time("20:00", [Span("11:00", "12:00")], ends: ended).WaitedForYou);
    }

    [Fact]
    public void AReopenedDeliverable_LeavesOutTheTimeItWasDone()
    {
        // Open 09:00-13:00, done 10:00-12:00 in between.
        var t = Time("14:00", [Span("09:00", "13:00")], ends: [new DeliverableEnd(At("10:00"), "completed", At("12:00"))]);
        Assert.Equal(new WaitedForYou(Min(120), Min(120)), t.WaitedForYou);
        Assert.Equal(Min(120), Share(t, C.WasDone));
    }

    [Fact]
    public void NothingEverAsked_LeavesTheFieldOut_AndACardNeverHasIt()
    {
        foreach (var t in new[] { Time("12:00", null), Time("12:00", []), Card(C.WaitingOnYou, "12:00").Time })
        {
            Assert.Null(t.WaitedForYou);
            Assert.False(t.ToJson().ContainsKey("waitedForYou"));
            Assert.DoesNotContain("Waited for the person", BoardTimeline.Describe(t));
        }
    }

    [Fact]
    public void TheDigestSaysItInOneLine_AndLeavesItOutWhenNothingWasAsked()
    {
        var thread = new List<Message> { Said("agent.instruction.web/Manager", new { text = "ship it" }, "person", "08:00") };
        var input = new DigestInput(Id, "web", "open", thread, [], [], [], new HashSet<string>(), At("22:00"));
        Assert.Contains("Waited for the person: 13 h 0 m, stood still for 12 h 50 m of it",
            DeliverableDigest.Build(input with { WaitedForYou = new WaitedForYou(Min(780), Min(770)) }).Text.Split('\n'));
        Assert.DoesNotContain("Waited for the person", DeliverableDigest.Build(input).Text);
    }

    // ---------------------------------------------------------------- from what is stored

    private Message Said(string type, object payload, string source, string at, long? causation = null, long deliverable = Id) =>
        new(++_seq, type, JsonSerializer.Serialize(payload), source, deliverable, causation, 0, At(at));

    private Message Root(long deliverable = Id) => Said("agent.instruction.web/Manager", new { text = "ship it" }, "person", "08:00", deliverable: deliverable);

    private static TempDb Db()
    {
        var db = new TempDb().WithTeams("web");
        Exec(db, "INSERT INTO members (team_id, name, role, cli, created_at) VALUES (1, 'Manager', 'manager', 'claude', 'then'), (1, 'Ada', 'member', 'claude', 'then');");
        return db;
    }

    private static void Exec(TempDb db, string sql)
    {
        using var c = new SqliteConnection(db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static string Iso(string at) => TimelineCalculator.Iso(At(at));

    private static string Decided(string? at) => at is null ? "NULL" : $"'{Iso(at)}'";

    /// <summary>A program's request as the app stores it: an integration ask named task:&lt;program&gt;.</summary>
    private static void AskProgram(TempDb db, long id, string at, string state = "pending", string? decided = null, long deliverable = Id) => Exec(db,
        $"INSERT INTO integration_asks (id, at, integration, team_id, member, args, reason, deliverable, causation_seq, task_id, state, decided_at) VALUES ({id}, '{Iso(at)}', 'task:load-test', 1, 'web/Manager', '[]', 'r', {deliverable}, 1, 1, '{state}', {Decided(decided)});");

    private static TimeSummary TimeOf(TempDb db, string now, params Message[] thread)
    {
        var timeline = new BoardTimeline(new BoardStore(db.ConnectionString));
        var one = timeline.OfDeliverable(Id, thread, [], At(now))!.Time;
        // The Deliverables page reads many at once and says the same.
        var many = timeline.TimesOf(new Dictionary<long, IReadOnlyList<Message>> { [Id] = thread }, [], At(now))[Id];
        Assert.Equal(one.ToJson().ToJsonString(), many.ToJson().ToJsonString());
        Assert.Equal(one.OverallMs, one.Breakdown.Sum(b => b.Ms));
        return one;
    }

    [Fact]
    public void AProgramRequestWaitingForItsAllow_IsWaitingOnYou_ThoughNoHostRunExistsYet()
    {
        using var db = Db();
        AskProgram(db, 12, "08:30");
        Assert.Empty(new BoardStore(db.ConnectionString).HostRunsOf(Id));
        var t = TimeOf(db, "21:30", Root());
        Assert.Equal(new WaitedForYou(Min(780), Min(780)), t.WaitedForYou);
        Assert.Equal((Min(30), Min(780)), (Share(t, C.Idle), Share(t, C.WaitingOnYou)));
    }

    [Theory]
    [InlineData("approved")]
    [InlineData("declined")]
    public void AnAnsweredRequest_EndsTheWait_WhateverTheAnswer(string state)
    {
        using var db = Db();
        AskProgram(db, 12, "09:00", state, "10:00");
        Assert.Equal(new WaitedForYou(Min(60), Min(60)), TimeOf(db, "12:00", Root()).WaitedForYou);
    }

    [Fact]
    public void AnOlderFinishedDeliverable_GetsItToo_ARequestStillOpenStopsAtItsEnd()
    {
        using var db = Db();
        AskProgram(db, 12, "09:00");
        var t = TimeOf(db, "20:00", Root(), Said(MessageTypes.DeliverableCompleted, new { delivered = "done" }, "web/Manager", "10:30"));
        Assert.Equal(("completed", new WaitedForYou(Min(90), Min(90))), (t.EndedHow, t.WaitedForYou));
    }

    [Fact]
    public void EveryKindOfRequestCounts_AJoinedAskToo_AndAnotherDeliverablesOrNobodysDoesNot()
    {
        using var db = Db();
        Exec(db, $"INSERT INTO network_asks (at, team_id, member, host, last_seen, deliverable, state, decided_at) VALUES ('{Iso("09:00")}', 1, 'web/Ada', 'a.example', 'x', {Id}, 'allowed', '{Iso("09:10")}');");
        Exec(db, $"INSERT INTO tool_asks (at, team_id, tool, member, last_seen, deliverable, state, decided_at) VALUES ('{Iso("10:00")}', 1, 'node', 'web/Ada', 'x', {Id}, 'installed', '{Iso("10:10")}');");
        Exec(db, $"INSERT INTO folder_asks (at, team_id, member_id, member, asked_by, path, access, reason, deliverable, state, decided_at) VALUES ('{Iso("11:00")}', 1, 2, 'web/Ada', 'web/Ada', 'C:/x', 'read', 'r', {Id}, 'denied', '{Iso("11:10")}');");
        AskProgram(db, 12, "12:00", "approved", "12:30", deliverable: 99);
        Exec(db, $"INSERT INTO integration_ask_joins (ask_id, at, member, deliverable, causation_seq, reason) VALUES (12, '{Iso("12:20")}', 'web/Ada', {Id}, 1, 'r');");
        Exec(db, $"INSERT INTO network_asks (at, team_id, member, host, last_seen, deliverable) VALUES ('{Iso("13:00")}', 1, 'web/Ada', 'b.example', 'x', NULL);");
        // 10 + 10 + 10 minutes, and 10 of the joined ask; a tool still installing waits on.
        Assert.Equal(Min(40), TimeOf(db, "14:00", Root()).WaitedForYou!.Ms);
        Exec(db, $"INSERT INTO tool_asks (at, team_id, tool, member, last_seen, deliverable, state) VALUES ('{Iso("13:30")}', 1, 'python', 'web/Ada', 'x', {Id}, 'installing');");
        Assert.Equal(Min(70), TimeOf(db, "14:00", Root()).WaitedForYou!.Ms);
    }

    [Fact]
    public void AQuestion_CountsFromAskedToAnswered()
    {
        using var db = Db();
        var asked = Said(MessageTypes.NeedsDecision, new { question = "MIT?" }, "web/Manager", "09:00");
        var answer = Said("agent.instruction.web/Manager", new { text = "MIT" }, "person", "09:45", asked.Seq);
        Assert.Equal(new WaitedForYou(Min(45), Min(45)), TimeOf(db, "12:00", Root(), asked, answer).WaitedForYou);
    }

    [Fact]
    public void TheManagersBlockedReport_CountsUntilThePersonSaysSomething_OrItMovesOn()
    {
        using var db = Db();
        var root = Root();
        var blocked = Said(MessageTypes.Blocked, new { reason = "merge it" }, "web/Manager", "09:00");
        Assert.Equal(Min(180), TimeOf(db, "12:00", root, blocked).WaitedForYou!.Ms);
        Assert.Equal(Min(60), TimeOf(db, "12:00", root, blocked, Said("agent.instruction.web/Manager", new { text = "merged" }, "person", "10:00")).WaitedForYou!.Ms);
        Assert.Equal(Min(90), TimeOf(db, "12:00", root, blocked, Said(MessageTypes.Progress, new { status = "going on" }, "web/Manager", "10:30")).WaitedForYou!.Ms);
    }

    [Fact]
    public void AMembersBlockedReport_CountsOnlyOnceTheManagerLetItStandFor15Minutes()
    {
        using var db = Db();
        var root = Root();
        var blocked = Said(MessageTypes.Blocked, new { reason = "which port?" }, "web/Ada", "09:00");
        Assert.Null(TimeOf(db, "09:10", root, blocked).WaitedForYou);
        Assert.Equal(Min(45), TimeOf(db, "10:00", root, blocked).WaitedForYou!.Ms);
        Assert.Null(TimeOf(db, "10:00", root, blocked, Said("agent.instruction.web/Ada", new { text = "8080" }, "web/Manager", "09:05")).WaitedForYou);
        Assert.Equal(Min(15), TimeOf(db, "10:00", root, blocked, Said("agent.instruction.web/Ada", new { text = "8080" }, "web/Manager", "09:30")).WaitedForYou!.Ms);
    }

    [Fact]
    public void ABlockedReportNamingRequests_EndsWithTheLastOfThem_AndOneThatIsGoneWaitsForNobody()
    {
        using var db = Db();
        var root = Root();
        var blocked = Said(MessageTypes.Blocked, new { reason = "allow it", requests = new[] { "ask:12", "network:7" } }, "web/Manager", "09:00");
        Assert.Null(TimeOf(db, "12:00", root, blocked).WaitedForYou);
        // Made in no deliverable, so only the report ties them to this one.
        AskProgram(db, 12, "08:50", "approved", "09:30", deliverable: 0);
        Exec(db, $"INSERT INTO network_asks (id, at, team_id, member, host, last_seen, state, decided_at) VALUES (7, '{Iso("08:50")}', 1, 'web/Ada', 'a.example', 'x', 'denied', '{Iso("10:00")}');");
        Assert.Equal(Min(60), TimeOf(db, "12:00", root, blocked).WaitedForYou!.Ms);
    }

    [Fact]
    public void ABlockedReportAskingToCloseDeliverables_EndsWhenTheyHaveAllEnded()
    {
        using var db = Db();
        Exec(db, $"INSERT INTO messages (seq, type, payload, source, correlation_id, depth, occurred_at) VALUES (40, '{MessageTypes.DeliverableClosed}', '{{}}', 'person', 40, 0, '{Iso("09:20")}');");
        var root = Root();
        Assert.Equal(Min(20), TimeOf(db, "12:00", root, Said(MessageTypes.Blocked, new { reason = "close it?", closes = new[] { 40 } }, "web/Manager", "09:00")).WaitedForYou!.Ms);
        Assert.Equal(Min(180), TimeOf(db, "12:00", root, Said(MessageTypes.Blocked, new { reason = "close them?", closes = new[] { 40, 41 } }, "web/Manager", "09:00")).WaitedForYou!.Ms);
    }

    [Fact]
    public void ABlockedReportOnACard_EndsWhenTheCardIsDone()
    {
        using var db = Db();
        var store = new BoardStore(db.ConnectionString);
        var card = store.AddCard("web", "Manager", null, "Merge", "", "blocked", Lanes.NeedsYou, Id, Iso("08:30"));
        var root = Root();
        var blocked = Said(MessageTypes.Blocked, new { reason = "merge it", card = card.Id }, "web/Manager", "09:00");
        Assert.Equal(Min(180), TimeOf(db, "12:00", root, blocked).WaitedForYou!.Ms);
        store.Save(card with { Status = "done", Lane = Lanes.Done }, Iso("10:00"));
        Assert.Equal(Min(60), TimeOf(db, "12:00", root, blocked).WaitedForYou!.Ms);
    }

    [Fact]
    public void ManyDeliverables_AreReadInTheSameNumberOfStatementsAsOne()
    {
        using var db = Db();
        var store = new BoardStore(db.ConnectionString);
        long Statements(int n)
        {
            var threads = new Dictionary<long, IReadOnlyList<Message>>();
            for (var id = 1000L; id < 1000 + n; id++)
                threads[id] = [Root(id), Said(MessageTypes.Blocked, new { reason = "r", requests = new[] { "ask:12" }, closes = new[] { 40 } }, "web/Manager", "09:00", deliverable: id)];
            var before = store.Queries;
            Assert.Equal(n, new BoardTimeline(store).TimesOf(threads, [], At("12:00")).Count);
            return store.Queries - before;
        }
        Assert.Equal(Statements(1), Statements(50));
    }
}
