using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Concierge;
using Yawble.Core.Ipc;
using Yawble.Core.Tests.Bus;

namespace Yawble.Core.Tests.Concierge;

/// <summary>
/// team_deliverables says when each ended one ended, takes a time range ("today" is the local calendar day), and never cuts
/// the list silently; the list tools say first that they cover this computer only; system_status carries the release line.
/// Fakes only: a temp database whose bus log is written through the store with a manual clock, and the zone New York.
/// </summary>
public class DeliverableRangeTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly TempDb _db = new();
    private readonly DeliverableExpiryTests.ManualClock _clock = new(new DateTimeOffset(2026, 12, 24, 22, 14, 0, TimeSpan.Zero));
    private BusEngine _bus = null!;
    private BusStore _store = null!;
    private TimeZoneInfo _ny = null!;
    private IDisposable _zone = null!;

    public async ValueTask InitializeAsync()
    {
        _ny = TimeZoneInfo.GetSystemTimeZones().First(z => z.Id is "America/New_York" or "Eastern Standard Time");
        _zone = ConciergeTime.Use(_ny);
        _store = new BusStore(_db.ConnectionString, _clock);
        _bus = new BusEngine(_store, new ScriptedRunner(), new BusOptions { IdleOffer = false, StallWatch = false });
        await _bus.CreateTeamAsync("Alpha", ct: Ct);
    }

    public async ValueTask DisposeAsync()
    {
        _zone.Dispose();
        await _bus.DisposeAsync();
        _db.Dispose();
    }

    private static DateTimeOffset Utc(string iso) => DateTimeOffset.Parse(iso, System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>A deliverable started at <paramref name="start"/> and, when an end type is given, ended at <paramref name="end"/>.</summary>
    private long Seed(string title, string start, string? endType = null, string? end = null, object? payload = null)
    {
        _clock.Now = Utc(start);
        var root = _store.Append(new NewMessage(MessageTypes.InstructionPrefix + "Alpha/Manager", JsonSerializer.Serialize(new { text = title }), MessageTypes.PersonSource));
        if (endType is not null)
        {
            _clock.Now = Utc(end!);
            _store.Append(new NewMessage(endType, JsonSerializer.Serialize(payload ?? new { delivered = "done" }),
                endType == MessageTypes.DeliverableClosed ? MessageTypes.PersonSource : "Alpha/Manager", root.Seq));
        }
        return root.Seq;
    }

    private long Done(string title, string end) => Seed(title, "2026-11-20T15:00:00Z", MessageTypes.DeliverableCompleted, end);

    private ConciergeTools Tools(Func<string, JsonNode?>? answer = null) => new(_bus, new ConciergeStore(_db.ConnectionString),
        (m, _, _) => answer?.Invoke(m) is { } r ? Task.FromResult<JsonNode?>(r) : throw new RpcException("unknown_method", m),
        () => null, "c1", _clock, null, false, new ConciergeTurn("c1", byPerson: true, remote: false));

    private async Task<string> Call(string now, JsonObject args, Func<string, JsonNode?>? answer = null)
    {
        _clock.Now = Utc(now);
        args["team"] = "Alpha";
        var (text, error) = await Tools(answer).CallToolAsync("team_deliverables", args, Ct);
        Assert.False(error, text);
        return text;
    }

    private async Task<string> Refused(JsonObject args)
    {
        _clock.Now = Utc("2026-12-24T22:14:00Z");
        args["team"] = "Alpha";
        var (text, error) = await Tools().CallToolAsync("team_deliverables", args, Ct);
        Assert.True(error, text);
        return text;
    }

    private static JsonObject Range(string range) => new() { ["range"] = range };

    // ------------------------------------------------------------------ end times

    [Fact]
    public async Task EachEndedOne_ShowsWhenItWasCompletedClosedOrExpired_InLocalTime_AndAnExpiredOneTellsTheTwoTimesApart()
    {
        var done = Done("Finished work", "2026-12-24T15:39:00Z");
        var closed = Seed("Dropped work", "2026-12-20T15:00:00Z", MessageTypes.DeliverableClosed, "2026-12-22T01:30:00Z", new { reason = "not needed" });
        var expired = Seed("Idle work", "2026-12-01T15:00:00Z", MessageTypes.DeliverableExpired, "2026-12-24T14:00:00Z",
            new { endedAt = "2026-12-10T12:00:00Z", expiredAt = "2026-12-24T14:00:00Z", reason = "idle" });

        var text = await Call("2026-12-24T22:14:00Z", []);
        Assert.Contains($"#{done} [completed] Finished work", text);
        Assert.Contains($"completed 2026-12-24 10:39 ({_ny.Id})", text);
        Assert.Contains($"closed 2026-12-21 20:30 ({_ny.Id})", text);
        Assert.Contains($"expired 2026-12-24 09:00 ({_ny.Id})", text);
        Assert.Contains($"last activity 2026-12-10 07:00 ({_ny.Id})", text);
        Assert.Contains($"#{closed} [closed] Dropped work", text);
        Assert.Contains($"#{expired} [expired] Idle work", text);
        Assert.DoesNotMatch(new Regex(@"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}|\d{2}:\d{2}(Z|\+00:00)\b| UTC\b"), text);
    }

    // ------------------------------------------------------------------ the range

    [Theory]
    [InlineData("2026-12-24T22:14:00Z")] // 17:14
    [InlineData("2026-12-25T00:30:00Z")] // 19:30, the UTC date is already the next day
    public async Task Today_IsTheLocalDay_AtEveningTimes_WhenTheUtcDateIsTomorrow(string now)
    {
        var early = Done("Before the day", "2026-12-24T04:59:00Z"); // 23:59 the day before
        var start = Done("At local midnight", "2026-12-24T05:00:00Z"); // 00:00
        var late = Done("Evening work", "2026-12-24T23:30:00Z"); // 18:30: later than 17:14, still the same day
        var open = Seed("Old open work", "2026-10-01T15:00:00Z");

        var text = await Call(now, Range("today"));
        Assert.Contains($"{_ny.Id}, 24 hours", text);
        Assert.Contains($"#{start} [completed] At local midnight", text);
        Assert.Contains($"#{late} [completed] Evening work", text);
        Assert.DoesNotContain($"#{early} ", text);
        Assert.Contains($"#{open} [", text);
        Assert.Contains("open now", text.Split('\n').Single(l => l.StartsWith($"#{open} ", StringComparison.Ordinal)));
        Assert.DoesNotContain("open now", text.Split('\n').Single(l => l.StartsWith($"#{start} ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Today_JustAfterMidnight_IsTheNewDay_AndYesterdayHoldsTheEveningBefore()
    {
        var evening = Done("Yesterday evening", "2026-12-25T04:59:00Z"); // 23:59 on the 24th
        var firstMinutes = Done("Just after midnight", "2026-12-25T05:01:00Z"); // 00:01 on the 25th

        var today = await Call("2026-12-25T05:05:00Z", Range("today")); // 00:05
        Assert.Contains($"#{firstMinutes} ", today);
        Assert.DoesNotContain($"#{evening} ", today);
        var yesterday = await Call("2026-12-25T05:05:00Z", Range("yesterday"));
        Assert.Contains($"#{evening} ", yesterday);
        Assert.DoesNotContain($"#{firstMinutes} ", yesterday);
    }

    [Fact]
    public async Task OneEndingExactlyAtLocalMidnight_BelongsToTheNewDayOnly()
    {
        var atMidnight = Done("At midnight", "2026-12-25T05:00:00Z"); // 00:00 on the 25th
        Assert.Contains($"#{atMidnight} ", await Call("2026-12-25T15:00:00Z", Range("today")));
        Assert.DoesNotContain($"#{atMidnight} ", await Call("2026-12-25T15:00:00Z", Range("yesterday")));
    }

    [Fact]
    public async Task TheSpringClockChangeDay_Is23Hours_AndItsEdgesAreRight()
    {
        var before = Done("Day before", "2026-03-08T04:59:00Z"); // 23:59 EST on the 7th
        var first = Done("First minute", "2026-03-08T05:00:00Z"); // 00:00 EST
        var last = Done("Last minute", "2026-03-09T03:59:00Z"); // 23:59 EDT on the 8th
        var after = Done("Next day", "2026-03-09T04:00:00Z"); // 00:00 EDT on the 9th

        var text = await Call("2026-03-08T20:00:00Z", Range("today"));
        Assert.Contains($"{_ny.Id}, 23 hours", text);
        Assert.Contains($"#{first} ", text);
        Assert.Contains($"#{last} ", text);
        Assert.DoesNotContain($"#{before} ", text);
        Assert.DoesNotContain($"#{after} ", text);
    }

    [Fact]
    public async Task TheAutumnClockChangeDay_Is25Hours_AndItsEdgesAreRight()
    {
        var before = Done("Day before", "2026-11-01T03:59:00Z"); // 23:59 EDT on 31 Oct
        var first = Done("First minute", "2026-11-01T04:00:00Z"); // 00:00 EDT
        var last = Done("Last minute", "2026-11-02T04:59:00Z"); // 23:59 EST on 1 Nov
        var after = Done("Next day", "2026-11-02T05:00:00Z"); // 00:00 EST on 2 Nov

        var text = await Call("2026-11-01T20:00:00Z", Range("today"));
        Assert.Contains($"{_ny.Id}, 25 hours", text);
        Assert.Contains($"#{first} ", text);
        Assert.Contains($"#{last} ", text);
        Assert.DoesNotContain($"#{before} ", text);
        Assert.DoesNotContain($"#{after} ", text);
    }

    [Fact]
    public async Task FromAndTo_AreLocalDates_ToIsAWholeDay_AndToCanBeLeftOut()
    {
        var a = Done("Dec 20", "2026-12-21T03:00:00Z"); // 22:00 on the 20th
        var b = Done("Dec 22", "2026-12-22T17:00:00Z");
        var c = Done("Dec 24", "2026-12-24T17:00:00Z");

        var span = await Call("2026-12-24T22:14:00Z", new JsonObject { ["from"] = "2026-12-21", ["to"] = "2026-12-22" });
        Assert.Contains($"#{b} ", span);
        Assert.DoesNotContain($"#{a} ", span);
        Assert.DoesNotContain($"#{c} ", span);
        var open = await Call("2026-12-24T22:14:00Z", new JsonObject { ["from"] = "2026-12-22" });
        Assert.Contains($"#{b} ", open);
        Assert.Contains($"#{c} ", open);
        Assert.DoesNotContain($"#{a} ", open);
        var nulls = await Call("2026-12-24T22:14:00Z", new JsonObject { ["range"] = null, ["from"] = null, ["to"] = null });
        Assert.Contains($"#{a} ", nulls);
    }

    [Theory]
    [InlineData("range", "week")]
    [InlineData("from", "yesterday")]
    [InlineData("from", "2026-13-40")]
    [InlineData("to", "2026-12-24")]
    public async Task AWrongRange_IsRefusedWithTheFormsItTakes(string key, string value)
    {
        Done("Some work", "2026-12-24T15:00:00Z");
        var text = await Refused(new JsonObject { [key] = value });
        Assert.StartsWith("refused:", text);
        Assert.Contains("\"today\" or \"yesterday\"", text);
        Assert.Contains("YYYY-MM-DD", text);
    }

    [Fact]
    public async Task AReversedRange_AndARangeWithFromOrTo_AreRefused()
    {
        Assert.Contains("is after to", await Refused(new JsonObject { ["from"] = "2026-12-24", ["to"] = "2026-12-20" }));
        Assert.Contains("cannot be combined", await Refused(new JsonObject { ["range"] = "today", ["from"] = "2026-12-20" }));
    }

    // ------------------------------------------------------------------ nothing cut silently

    [Fact]
    public async Task MoreThan20EndedOnes_InADay_AreAllListed_AndThePlainListSaysHowManyItLeavesOut()
    {
        for (var i = 0; i < 230; i++) Done($"Work {i}", $"2026-12-24T{14 + i / 60:00}:{i % 60:00}:00Z");
        Seed("Older", "2026-12-01T15:00:00Z", MessageTypes.DeliverableCompleted, "2026-12-02T15:00:00Z");

        var day = await Call("2026-12-24T22:14:00Z", Range("today"));
        Assert.Equal(230, day.Split('\n').Count(l => l.StartsWith('#') && l.Contains("] Work ")));
        Assert.DoesNotContain("not listed", day);
        Assert.DoesNotContain("] Older", day);

        var plain = await Call("2026-12-24T22:14:00Z", []);
        Assert.Equal(20, plain.Split('\n').Count(l => l.StartsWith('#')));
        Assert.Contains("211 older completed, closed or expired deliverable(s) are not listed", plain);
        Assert.Contains("range", plain.Split('\n')[^1]);
    }

    [Fact]
    public async Task OpenOnesAmongTheNewest20_TakeTheirPlaces_TheHeadingIsTrue_AndTheLeftOutCountIsExact()
    {
        for (var i = 0; i < 30; i++) Done($"Work {i}", $"2026-12-02T{i / 60:00}:{i % 60:00}:00Z");
        var old = Seed("Very old open", "2026-10-01T15:00:00Z");
        for (var i = 0; i < 5; i++) Seed($"Open {i}", $"2026-12-10T10:0{i}:00Z");

        var plain = await Call("2026-12-24T22:14:00Z", []);
        var lines = plain.Split('\n').Where(l => l.StartsWith('#')).ToList();
        Assert.Contains("(the newest 20, and every older open one):", plain);
        Assert.DoesNotContain("ended):", plain);
        Assert.Equal(5, lines.Count(l => l.Contains("] Open ")));
        Assert.Equal(15, lines.Count(l => l.Contains("] Work ")));
        Assert.Contains(lines, l => l.StartsWith($"#{old} ", StringComparison.Ordinal));
        Assert.Equal(21, lines.Count);
        // 30 ended, 15 of them shown: 15 left out.
        Assert.Contains("15 older completed, closed or expired deliverable(s) are not listed", plain);
    }

    [Fact]
    public async Task TheSafetyLimitOfARange_CountsWhatItLeavesOut()
    {
        for (var i = 0; i < 8; i++) Done($"Work {i}", $"2026-12-24T14:{i:00}:00Z");
        var open = Seed("Still open", "2026-12-01T15:00:00Z");

        _clock.Now = Utc("2026-12-24T22:14:00Z");
        var range = (Utc("2026-12-24T05:00:00Z"), Utc("2026-12-25T05:00:00Z"));
        var capped = await _bus.DeliverableListingAsync("Alpha", 20, range, Ct, rangeCap: 5);
        Assert.Equal(3, capped.LeftOut);
        Assert.Equal(6, capped.Items.Count); // five ended ones, the newest, and the open one
        Assert.Contains(capped.Items, s => s.Id == open && s.State == "open");
        var all = await _bus.DeliverableListingAsync("Alpha", 20, range, Ct);
        Assert.Equal(0, all.LeftOut);
        Assert.Equal(9, all.Items.Count);
    }

    [Fact]
    public async Task ARangeWithNothingInIt_SaysSo_AndAnOpenOneIsStillListed()
    {
        Done("Long ago", "2026-12-01T15:00:00Z");
        Assert.Contains("no deliverable ended in 2026-12-24", await Call("2026-12-24T22:14:00Z", Range("today")));
        var open = Seed("Open work", "2026-12-01T15:00:00Z");
        Assert.Contains($"#{open} ", await Call("2026-12-24T22:14:00Z", Range("today")));
    }

    // ------------------------------------------------------------------ this computer only

    private static JsonNode? Link(string state) => new JsonObject { ["state"] = state };

    [Theory]
    [InlineData("connected", true)]
    [InlineData("offline", true)]
    [InlineData("off", false)]
    [InlineData("awaiting", false)]
    public async Task TeamList_AndTeamDeliverables_SayFirstTheyCoverThisComputerOnly_AndPointToTheCloudOnlyWhenLinked(string state, bool linked)
    {
        Done("Some work", "2026-12-24T15:00:00Z");
        JsonNode? Answer(string m) => m == "link.status" ? Link(state) : null;
        _clock.Now = Utc("2026-12-24T22:14:00Z");
        foreach (var (tool, args) in new[] { ("team_list", new JsonObject()), ("team_deliverables", new JsonObject { ["team"] = "Alpha" }) })
        {
            var (text, error) = await Tools(Answer).CallToolAsync(tool, args, Ct);
            Assert.False(error, text);
            Assert.StartsWith("Scope: this answer covers only the teams on this computer.", text);
            Assert.Equal(linked, text.Contains("Organization's Concierge", StringComparison.Ordinal));
            if (!linked) Assert.Contains("not linked to Yawble Cloud", text.Split('\n')[0]);
        }
    }

    [Fact]
    public async Task AnUnreadableLinkState_SaysItCouldNotBeRead_NotThatTheComputerIsUnlinked_AndDoesNotPointToTheCloud()
    {
        // No link.status answer at all (the call fails), and an answer with no state.
        foreach (var answer in new Func<string, JsonNode?>[] { _ => null, m => m == "link.status" ? new JsonObject() : null })
        {
            var (text, error) = await Tools(answer).CallToolAsync("team_list", [], Ct);
            Assert.False(error, text);
            Assert.StartsWith("Scope: this answer covers only the teams on this computer.", text);
            var first = text.Split('\n')[0];
            Assert.Contains("could not be read", first);
            Assert.DoesNotContain("is not linked", first);
            Assert.DoesNotContain("Organization's Concierge", text);
        }
    }

    [Theory]
    [InlineData("connected", true)]
    [InlineData("off", false)]
    public async Task BacklogList_SaysFirstItCoversThisComputerOnly(string state, bool linked)
    {
        var tools = new ConciergeReadTools(_bus, (m, _, _) => Task.FromResult<JsonNode?>(m switch
        {
            "backlog.list" => new JsonArray(),
            "link.status" => Link(state),
            _ => throw new RpcException("unknown_method", m),
        }), _db.ConnectionString, remote: false);
        var text = await tools.CallAsync("backlog_list", [], Ct);
        Assert.StartsWith("Scope: this answer covers only the teams on this computer.", text);
        Assert.Equal(linked, text.Contains("Organization's Concierge", StringComparison.Ordinal));
        Assert.Contains("The backlog is empty.", text);
    }

    // ------------------------------------------------------------------ the release line

    private async Task<string> Status(Func<string, JsonNode?> updates)
    {
        var tools = new ConciergeReadTools(_bus, (m, _, _) => m == "updates.status" ? Task.FromResult(updates(m)) : throw new RpcException("unknown_method", m),
            _db.ConnectionString, remote: false);
        var text = await tools.CallAsync("system_status", [], Ct);
        return text.Split('\n').Single(l => l.StartsWith("Release:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SystemStatus_SaysWhatThisComputerRuns_TheNewestReleaseSeen_AndWhenItWasChecked_InLocalTime()
    {
        var line = await Status(_ => new JsonObject
        {
            ["current"] = "1.4.0", ["latest"] = "1.5.0", ["available"] = true, ["checkedAt"] = "2026-12-24T22:14:00.0000000Z",
        });
        Assert.Contains("this computer runs 1.4.0", line);
        Assert.Contains("newest release seen 1.5.0 (newer than this computer's)", line);
        Assert.Contains($"last checked 2026-12-24 17:14 ({_ny.Id})", line);
        Assert.Contains("this app only", line);
        Assert.DoesNotContain("T22:14", line);
    }

    [Fact]
    public async Task SystemStatus_WithNoReleaseSeen_OrNeverChecked_SaysSo()
    {
        var none = await Status(_ => new JsonObject { ["current"] = "1.4.0", ["latest"] = null, ["available"] = false, ["checkedAt"] = "2026-12-24T22:14:00Z" });
        Assert.Contains("no newer release seen", none);
        var never = await Status(_ => new JsonObject { ["current"] = "1.4.0", ["latest"] = null, ["available"] = false, ["checkedAt"] = null });
        Assert.Contains("not checked yet", never);
        Assert.DoesNotContain("last checked", never);
    }

    [Fact]
    public async Task SystemStatus_WhenTheReleaseCannotBeRead_SaysTheNoteMayBeOutOfDate_AndStartsNoCheck()
    {
        var calls = new List<string>();
        var tools = new ConciergeReadTools(_bus, (m, _, _) =>
        {
            calls.Add(m);
            throw new RpcException("forbidden", "not from here");
        }, _db.ConnectionString, remote: false);
        var line = (await tools.CallAsync("system_status", [], Ct)).Split('\n').Single(l => l.StartsWith("Release:", StringComparison.Ordinal));
        Assert.Contains("not available from here", line);
        Assert.Contains("may be out of date", line);
        Assert.DoesNotContain("updates.check", calls);
        Assert.DoesNotContain("updates.download", calls);
        var empty = await Status(_ => null);
        Assert.Contains("may be out of date", empty);
    }

    // ------------------------------------------------------------------ the Role

    [Fact]
    public void TheRole_SaysThisComputerOnly_AndChecksReleaseNotes_InsideTheLimit()
    {
        Assert.Contains("only this computer's teams", ConciergePrompt.Role);
        Assert.Contains("system_status's Release", ConciergePrompt.Role);
        var prompt = ConciergePrompt.Build("- Alpha", null, "", [], DateTimeOffset.UtcNow);
        Assert.True(prompt.Length < ConciergePrompt.MaxChars, $"the base prompt is {prompt.Length} characters");
    }
}
