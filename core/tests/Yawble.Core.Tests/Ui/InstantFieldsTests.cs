using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Connections;
using Yawble.Core.Gateway;
using Yawble.Core.Integrations;
using Yawble.Core.Launch;
using Yawble.Core.Link;
using Yawble.Core.Ops;
using Yawble.Core.Scripts;
using Yawble.Core.Triggers;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Connections;
using Yawble.Core.Ui.Routes;

namespace Yawble.Core.Tests.Ui;

/// <summary>
/// Person-facing sentences name no clock time: the instant goes in its own field (ISO, UTC) and the screen shows it in the
/// viewer's zone. Each instant here sits around local midnight in America/New_York, where the UTC day and the local day
/// differ, so a sentence formatted on the computer (or in UTC) would show the wrong day to a viewer there.
/// </summary>
public class InstantFieldsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>23:58 on 14 December in New York (EST, UTC-5); 04:58 on the 15th in UTC.</summary>
    private static readonly DateTimeOffset Edge = new(2026, 12, 15, 4, 58, 0, TimeSpan.Zero);

    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    private static string Iso(DateTimeOffset t) => t.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    /// <summary>No "UTC", no clock time (14:05) and no date (2026-12-15) in a sentence the person reads.</summary>
    private static void AssertNamesNoTime(string? sentence)
    {
        Assert.NotNull(sentence);
        Assert.DoesNotContain("UTC", sentence);
        Assert.DoesNotMatch(new Regex(@"\d{1,2}:\d{2}"), sentence);
        Assert.DoesNotMatch(new Regex(@"\d{4}-\d{2}-\d{2}"), sentence);
    }

    /// <summary>The instant field crosses New York's midnight: the shell's local day is not the UTC one.</summary>
    private static void AssertCrossesLocalMidnight(DateTimeOffset before, string? field, DateTimeOffset expected)
    {
        Assert.NotNull(field);
        // ISO with its UTC offset ("Z" or "+00:00"), never a local one.
        Assert.True(field.EndsWith('Z') || field.EndsWith("+00:00", StringComparison.Ordinal), field);
        var at = DateTimeOffset.Parse(field, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        Assert.Equal(expected, at);
        Assert.Equal(new DateTime(2026, 12, 14), TimeZoneInfo.ConvertTime(before, NewYork).Date);
        Assert.Equal(new DateTime(2026, 12, 15), TimeZoneInfo.ConvertTime(at, NewYork).Date);
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    // ------------------------------------------------------------------ the member row's usage-limit reasons

    [Fact]
    public void ARateLimitReason_NamesNoTime_TheInstantIsRetryAfter_AndTheAgentsWakeKeepsIt()
    {
        var rate = TranscriptRateLimit.Read("rate limited\n", RunEnd.Failed, 1, false, false, null, Edge, NewYork);
        Assert.NotNull(rate);
        AssertNamesNoTime(rate.Reason);
        Assert.StartsWith(RateLimitedRun.Marker, rate.Reason); // still a rate-limited wait for the screens and the bus

        var result = SandboxAgentRunner.RateLimitedResult(new LaunchOutcome("k", RunEnd.Failed, rate.Reason, null, []) { RateLimitedUntil = rate.Until });
        Assert.Equal(rate.Reason, result.Reason);
        AssertCrossesLocalMidnight(Edge, result.Details![UsageLimitFields.RetryAfter] as string, Edge.AddMinutes(5));

        // A usage limit the gateway timed: the same, with its own sentence.
        var usage = SandboxAgentRunner.RateLimitedResult(new LaunchOutcome("k", RunEnd.Failed, "the agent CLI exited with code 1", null, []) { RateLimitedUntil = Edge.AddMinutes(5) });
        AssertNamesNoTime(usage.Reason);
        AssertCrossesLocalMidnight(Edge, usage.Details![UsageLimitFields.RetryAfter] as string, Edge.AddMinutes(5));

        // The Manager is an agent: its wake names the instant, in UTC, read from run.retryAfter.
        Message Failed(string reason) => new(1, MessageTypes.Failed,
            JsonSerializer.Serialize(new { reason, failureClass = FailureClasses.Rate, handedBack = true, run = new { retryAfter = Iso(Edge.AddMinutes(5)) } }),
            "Alpha/Ada", 1, null, 1, Edge);
        Assert.Contains("waits until 2026-12-15 05:03:00 UTC", BatchText.TextOf(Failed(rate.Reason)));
        Assert.Contains("may run again from 2026-12-15 05:03:00 UTC", BatchText.TextOf(Failed(usage.Reason!)));
    }

    // ------------------------------------------------------------------ Needs you: a stalled deliverable

    [Fact]
    public void AStalledEntrysWhy_NamesNoTime_NudgedAtAndStalledSinceAreTheInstants()
    {
        var nudge = new Message(7, MessageTypes.Instruction(new MemberRef(1, 1, "Alpha", "Manager", MemberRole.Manager)),
            JsonSerializer.Serialize(new { text = "nudge", stallNudge = true }), MessageTypes.HostSource, 3, null, 1, Edge.AddMinutes(5));
        var nudged = NeedsYouRules.StalledWhy([nudge]);
        AssertNamesNoTime(nudged);
        Assert.EndsWith("; the Manager was nudged and did not act.", nudged);
        AssertNamesNoTime(NeedsYouRules.StalledWhy([]));

        var raise = new StallRaise(1, "Alpha", 3, Edge.AddMinutes(10), "Team Alpha: deliverable 3 stalled", "Build it", nudged, null, Edge.AddMinutes(5));
        var entry = OverviewRoutes.StalledEntry(raise, new Dictionary<long, DateTimeOffset> { [3] = Edge });
        AssertCrossesLocalMidnight(Edge, entry["nudgedAt"]!.GetValue<string>(), Edge.AddMinutes(5));
        Assert.Equal(Iso(Edge), entry["stalledSince"]!.GetValue<string>());
        // No stall clock for it (a raise that outlived its clock): null, not a made-up time.
        Assert.Null(OverviewRoutes.StalledEntry(raise, new Dictionary<long, DateTimeOffset>())["stalledSince"]);
    }

    // ------------------------------------------------------------------ Settings > Health: usage limits

    [Fact]
    public void HealthsUsageLimits_NameNoTime_LimitWaitsCarryTheInstants()
    {
        var until = Edge.AddMinutes(5);
        UsageHold Hold(string scope, string kind, DateTimeOffset? at, bool known) =>
            new(1, 2, "Alpha/Ada", scope == UsageLimitPolicy.AgentScope ? "agent:claude/default" : "member:Alpha/Ada", scope, "claude", "default", kind,
                at, known, at is null, 0, null, null, Edge, true, null);
        var check = DoctorService.UsageLimits([
            Hold(UsageLimitPolicy.AgentScope, UsageLimitKinds.Usage, until, false),
            Hold(UsageLimitPolicy.MemberScope, UsageLimitKinds.Rate, Edge.AddMinutes(-1), true),
            Hold(UsageLimitPolicy.AgentScope, UsageLimitKinds.Monthly, null, false),
        ], Edge);
        AssertNamesNoTime(check.Detail);
        Assert.Contains("every member on claude (default) waits for a usage limit for about 5 min more (the reset was not stated; the app's wait)", check.Detail);
        Assert.Contains("Alpha/Ada waits for a rate limit until its reset, which is due now", check.Detail);

        var waits = DoctorRpc.Check(check)["limitWaits"]!.AsArray();
        Assert.Equal(3, waits.Count);
        Assert.Equal(("every member on claude (default)", "a usage limit", false),
            (waits[0]!["who"]!.GetValue<string>(), waits[0]!["what"]!.GetValue<string>(), waits[0]!["resetKnown"]!.GetValue<bool>()));
        AssertCrossesLocalMidnight(Edge, waits[0]!["until"]!.GetValue<string>(), until);
        Assert.Equal(Iso(Edge.AddMinutes(-1)), waits[1]!["until"]!.GetValue<string>());
        Assert.Null(waits[2]!["until"]);

        // Every other check carries none.
        Assert.Null(DoctorRpc.Check(new DoctorCheck("x", "X", DoctorStatus.Ok, "fine"))["limitWaits"]);
    }

    // ------------------------------------------------------------------ Settings > Connections

    [Fact]
    public async Task AConnectionsStatusReason_NamesNoTime_TestedAtAndSignedInUntilAreTheInstants()
    {
        using var db = new TempDb();
        var clock = new Clock(Edge);
        await using var engine = new BusEngine(db.OpenStore(), new ScriptedRunner(), new BusOptions { SafetyPoll = TimeSpan.FromHours(1), IdleOffer = false });
        var conns = new ConnectionService(new MemoryCredentialStore(), db.ConnectionString, clock);
        var svc = new IntegrationService(db.ConnectionString, engine, clock, conns);
        var expires = Edge.AddMinutes(5);
        var id = conns.Save(null, "GitHub", [
            new("access_token", "Access token", true, null),
            new("expires_at", "Expires at", false, Iso(expires)),
        ], new Dictionary<string, string> { ["access_token"] = "at_generic_supersecret_0123" }, kind: "oauth").Id;

        var tested = (await svc.DispatchAsync("integrations.connectionTest", new JsonObject { ["id"] = id }, Ct))!;
        Assert.Equal("works", tested["status"]!.GetValue<string>());
        AssertNamesNoTime(tested["reason"]!.GetValue<string>());
        Assert.Equal(Iso(Edge), DateTimeOffset.Parse(tested["testedAt"]!.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        AssertCrossesLocalMidnight(Edge, tested["signedInUntil"]!.GetValue<string>(), expires);

        var listed = Assert.Single((await svc.DispatchAsync("integrations.connections", null, Ct))!.AsArray())!;
        AssertNamesNoTime(listed["statusReason"]!.GetValue<string>());
        AssertCrossesLocalMidnight(Edge, listed["signedInUntil"]!.GetValue<string>(), expires);
        Assert.NotNull(listed["testedAt"]);

        // Expired: needs reconnect, still no time in the words.
        clock.Now = expires.AddMinutes(1);
        var expired = (await svc.DispatchAsync("integrations.connectionTest", new JsonObject { ["id"] = id }, Ct))!;
        Assert.Equal("needs_reconnect", expired["status"]!.GetValue<string>());
        AssertNamesNoTime(expired["reason"]!.GetValue<string>());
    }

    // ------------------------------------------------------------------ Old questions: asked when, ended when

    [Fact]
    public void AnOldQuestionsAgeAndReopenQuestion_NameNoDayOrDate_OnlyElapsedTime()
    {
        // Asked at 23:30 on 14 December in New York (04:30 on the 15th in UTC); the deliverable ended at 23:50 there.
        var askedAt = Edge.AddMinutes(-28);
        var q = new Message(7, MessageTypes.NeedsDecision, "{}", "Alpha/Ada", 3, 3, 1, askedAt);
        var old = new OldDecision(q, "expired", Edge.AddMinutes(-8));
        // Read at 00:10 on the 15th in New York: "today" there is not the day it was asked, and the UTC date is
        // neither viewer's day. The words carry only elapsed time; the row's at and endedAt are the instants.
        var now = Edge.AddMinutes(12);
        Assert.Equal(new DateTime(2026, 12, 15), TimeZoneInfo.ConvertTime(now, NewYork).Date);
        Assert.Equal(new DateTime(2026, 12, 14), TimeZoneInfo.ConvertTime(askedAt, NewYork).Date);
        var age = old.Age(now);
        Assert.Equal("asked less than an hour ago, deliverable expired less than an hour ago", age);
        AssertNamesNoTime(age);
        Assert.DoesNotContain("today", age);
        var reopen = old.ReopenQuestion(now);
        AssertNamesNoTime(reopen);
        Assert.Equal("This deliverable ended less than an hour ago. Reopen it and wake the Manager?", reopen);
        Assert.Equal("asked 2 days ago, deliverable expired 2 days ago", old.Age(now.AddDays(2)));
    }

    // ------------------------------------------------------------------ A script's trigger, as the person approves it

    [Fact]
    public void ATriggersWhen_NamesTheLocalTimeAndItsZone_NotAUtcTime()
    {
        TriggerDraft Draft(string kind, int? every = null) =>
            new(null, 1, "Nightly", new TriggerSchedule(kind, every, null, null, Edge), "Check the build", false, true);

        var once = ScriptTriggerSchedules.When(Draft(TriggerKinds.Once), NewYork);
        Assert.Equal("once, at 2026-12-14 23:58 (America/New_York, UTC-05:00)", once);
        Assert.DoesNotContain("2026-12-15", once); // the UTC day is not the person's
        var every = ScriptTriggerSchedules.When(Draft(TriggerKinds.Every, 600), NewYork);
        Assert.Equal("every 10 minutes, starting 2026-12-14 23:58 (America/New_York, UTC-05:00)", every);
        // Summer time: the offset named is the one at that instant.
        var july = new TriggerDraft(null, 1, "N", new TriggerSchedule(TriggerKinds.Once, null, null, null, new DateTimeOffset(2026, 7, 1, 3, 30, 0, TimeSpan.Zero)), "x", false, true);
        Assert.Equal("once, at 2026-06-30 23:30 (America/New_York, UTC-04:00)", ScriptTriggerSchedules.When(july, NewYork));
    }

    // ------------------------------------------------------------------ Trigger fires and automatic resumes in the thread

    [Fact]
    public void ATriggerFiresText_NamesNoTime_WhenItFiredIsTheMessagesOwnTime()
    {
        using var db = new TempDb();
        var clock = new Clock(Edge);
        using var store = new BusStore(db.ConnectionString, clock);
        var team = store.CreateTeam("Alpha");
        var manager = store.AddMember(team, "Manager", MemberRole.Manager);
        var dev = store.AddMember(team, "Dev", MemberRole.Member);
        var published = new List<NewMessage>();
        var sweep = new TriggerSweep(store, m => { published.Add(m); return store.Append(m); }, () => { }, _ => false, _ => { }, repos: null, () => null, () => true);

        store.SaveTrigger(new TriggerDraft(null, dev.Id, "Nightly", new TriggerSchedule(TriggerKinds.Every, 3600, null, null, null), "Check the build", false, true),
            team, Edge.AddMinutes(-1));
        sweep.SweepTriggers(Edge);
        var told = Assert.Single(published);
        var text = JsonNode.Parse(told.Payload)!["text"]!.GetValue<string>();
        Assert.Equal("Scheduled work (trigger \"Nightly\"): Check the build", text);
        AssertNamesNoTime(text);
    }

    [Fact]
    public async Task AnAutomaticResumesText_NamesNoTime_HoldUntilIsTheInstant()
    {
        // The provider said to come back at 00:03 on the 15th in New York (05:03 UTC): the resume's words say only that
        // the time has passed; the instant is the payload's holdUntil.
        var retryAt = Edge.AddMinutes(5);
        var details = new Dictionary<string, object?> { ["retryAfter"] = Iso(retryAt) };
        var runner = new ScriptedRunner().On("Alpha/Ada", (_, _) => Task.FromResult(new RunResult(false, "usage limit", FailureClasses.Rate, details)));
        using var db = new TempDb();
        await using var engine = new BusEngine(db.OpenStore(), runner, new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false });
        await engine.CreateTeamAsync("Alpha", ct: Ct);
        await engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        await engine.StartAsync(Ct);
        var root = await engine.PersonTellAsync("Alpha", "Ada", "build it", ct: Ct);
        await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "Ada's limited run and the Manager's run");
        await engine.SweepTriggersAsync(retryAt.AddSeconds(1), Ct);

        using var s = db.OpenStore();
        var resume = s.Deliverable(root.Seq).Single(m => m.Payload.Contains($"\"{BusEngine.AutomaticResumeMarker}\":true", StringComparison.Ordinal));
        var payload = JsonNode.Parse(resume.Payload)!;
        var text = payload["text"]!.GetValue<string>();
        AssertNamesNoTime(text);
        Assert.Contains("the provider said when to come back, and that time has passed", text);
        AssertCrossesLocalMidnight(Edge, payload[BusEngine.HoldUntilField]!.GetValue<string>(), retryAt);
    }

    // ------------------------------------------------------------------ The organization's Activity: undo until

    [Fact]
    public void AnUndoLine_NamesNoDate_UndoUntilIsTheInstant()
    {
        AssertNamesNoTime(OrgRunHandler.UndoAvailable);
        AssertNamesNoTime(OrgRunHandler.UndoOfWhatRanAvailable);
        var line = new OrgActionActivity { At = Edge, Text = OrgRunHandler.UndoAvailable, Dim = true, UndoUntil = Edge.AddMinutes(5) };
        Assert.Equal(new DateTime(2026, 12, 15), TimeZoneInfo.ConvertTime(line.UndoUntil!.Value, NewYork).Date);
    }

    // ------------------------------------------------------------------ The network log's repeat summary

    [Fact]
    public void AGatewayRepeatSummary_NamesNoClockTime_OnlyHowLongBeforeItsRow()
    {
        using var db = new TempDb();
        var clock = new Clock(Edge.AddSeconds(-30)); // 23:57:30 in New York
        var log = new GatewayLog(db.ConnectionString, clock);
        GatewayEvent Denied() => new(7, "alpha/Wren", clock.Now, GatewayEventKinds.PathDenied, true, "model.yawble.internal", "POST", "/v1/files", 403, "path not allowed");
        for (var i = 0; i < GatewayLog.RepeatLimit + 3; i++) log.Write(Denied());
        clock.Now = Edge.AddMinutes(2).AddSeconds(5); // 00:00:35 on the 15th there: the next denial ends the window
        log.Write(Denied());

        var summary = Assert.Single(log.Read(7), e => e.Detail?.Contains("more like it", StringComparison.Ordinal) == true);
        Assert.Equal("path not allowed (and 3 more like it in the minute that began 2 min 35 s before this row, not logged one by one)", summary.Detail);
        AssertNamesNoTime(summary.Detail);
        Assert.Equal(Edge.AddMinutes(2).AddSeconds(5), summary.At);
        Assert.Equal("3 d 4 h", GatewayLog.Before(TimeSpan.FromHours(76)));
        Assert.Equal("45 s", GatewayLog.Before(TimeSpan.FromSeconds(45)));
    }
}
