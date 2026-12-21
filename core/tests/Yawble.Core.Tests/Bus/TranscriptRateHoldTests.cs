using System.Globalization;
using System.Text.Json;
using Yawble.Core.Bus;
using Xunit;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// A transcript rate limit (class "rate", the reason says "rate limited") waits out its retryAfter.
/// A usage limit is the same class and keeps today's wake, card failure, admission and automatic resume.
/// </summary>
public class TranscriptRateHoldTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Now = new(2026, 11, 9, 3, 0, 0, TimeSpan.Zero);

    /// <summary>The transcript's reason names no time (the instant is run.retryAfter), whatever the wait.</summary>
    private static string Reason(DateTimeOffset _) => Yawble.Core.Launch.TranscriptRateLimit.Reason;

    private static Message Failed(string reason, string failureClass, bool handedBack = false) =>
        new(1, MessageTypes.Failed, JsonSerializer.Serialize(new { reason, failureClass, handedBack, run = new { retryAfter = Now.ToString("O") } }),
            "Alpha/Ada", 1, null, 1, Now);

    [Fact]
    public void TheWakeSaysTheMemberWaits_AndDoesNotSayTheRunFailed()
    {
        var reason = Reason(Now.AddMinutes(30));
        var wake = BatchText.TextOf(Failed(reason, FailureClasses.Rate));
        Assert.Equal(
            $"Ada's run is rate limited: {reason}. The member waits until 2026-11-09 03:00:00 UTC; do not tell the member to resume before then.",
            wake);
        Assert.DoesNotContain("run failed", wake);

        // The phrase, not the whole sentence: still the wait, still not a failure.
        var contained = "stopped: rate limited while the model answered";
        var containedWake = BatchText.TextOf(Failed(contained, FailureClasses.Rate));
        Assert.StartsWith($"Ada's run is rate limited: {contained}.", containedWake);
        Assert.DoesNotContain("run failed", containedWake);

        // A different case, or a class other than "rate", stays a failure.
        Assert.Contains("run failed", BatchText.TextOf(Failed(reason.Replace("rate limited", "Rate Limited"), FailureClasses.Rate)));
        Assert.Contains("run failed", BatchText.TextOf(Failed(reason, FailureClasses.Failed)));
    }

    [Fact]
    public void AUsageLimitWakeStillSaysTheRunFailed()
    {
        // The reason names no time; the agent's wake reads the instant from run.retryAfter.
        var reason = Yawble.Core.Launch.SandboxAgentRunner.UsageLimitReason;
        Assert.Equal($"Ada's run failed: {reason}. It may run again from 2026-11-09 03:00:00 UTC. It did not hand back.", BatchText.TextOf(Failed(reason, FailureClasses.Rate)));
        Assert.Equal($"Ada's run failed: {reason}. It may run again from 2026-11-09 03:00:00 UTC.", BatchText.TextOf(Failed(reason, FailureClasses.Rate, handedBack: true)));
    }

    [Fact]
    public async Task ATellDuringTheWaitDoesNotStart_AndTheSweepStartsItAfterTheInstant()
    {
        var retryAt = Now.AddMinutes(30);
        var reason = Reason(retryAt);
        var details = new Dictionary<string, object?> { ["retryAfter"] = retryAt.ToString("O") };
        var adaRuns = 0;
        var manager = new List<string>();
        var runner = new ScriptedRunner()
            .On("Alpha/Ada", (_, _) =>
            {
                adaRuns++;
                return Task.FromResult(adaRuns == 1
                    ? new RunResult(false, reason, FailureClasses.Rate, details)
                    : RunResult.Ok);
            })
            .On("Alpha/Manager", (run, _) =>
            {
                manager.Add(run.Prompt);
                return Task.FromResult(RunResult.Ok);
            });
        using var db = new TempDb();
        var clock = new DeliverableExpiryTests.ManualClock(Now);
        await using var engine = new BusEngine(new BusStore(db.ConnectionString, clock), runner,
            new BusOptions { SafetyPoll = TimeSpan.FromHours(1), IdleOffer = false });
        engine.TriggerClock = () => clock.GetUtcNow();
        await engine.CreateTeamAsync("Alpha", ct: Ct);
        await engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        await engine.StartAsync(Ct);

        var root = await engine.PersonTellAsync("Alpha", "Ada", "build it", ct: Ct);
        await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "Ada's limited run and the Manager's run");
        Assert.Equal(1, AdaRuns(db));
        var wake = Assert.Single(manager);
        Assert.Equal(
            $"Ada's run is rate limited: {reason}. The member waits until 2026-11-09 03:30:00 UTC; do not tell the member to resume before then.",
            wake);

        await engine.PersonTellAsync("Alpha", "Ada", "continue", root.Seq, Ct);
        await Wait.UntilAsync(() => PendingAda(db) == 1, "the tell is waiting");
        await engine.PumpPassAsync(Ct);
        Assert.Equal(1, AdaRuns(db));

        clock.Now = retryAt.AddSeconds(-1);
        await engine.SweepTriggersAsync(clock.Now, Ct);
        await engine.PumpPassAsync(Ct);
        Assert.Equal(1, AdaRuns(db));
        Assert.Equal(0, Resumes(db, root.Seq));

        clock.Now = retryAt;
        await engine.SweepTriggersAsync(clock.Now, Ct);
        await Wait.UntilAsync(() => AdaRuns(db) >= 2, "Ada starts once the instant has passed");
        await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "the run after the instant");
        Assert.Equal(2, adaRuns);
        Assert.Equal(0, Resumes(db, root.Seq));
    }

    [Fact]
    public async Task AUsageLimitHoldsTheWholeAccount_TheTellAndTheManagersWakeWaitQueued_ThenStartAtTheInstant()
    {
        var retryAt = Now.AddMinutes(30);
        var reason = Yawble.Core.Launch.SandboxAgentRunner.UsageLimitReason;
        var details = new Dictionary<string, object?> { ["retryAfter"] = retryAt.ToString("O"), ["limitKind"] = "usage", ["resetKnown"] = true };
        var adaRuns = 0;
        string? wake = null;
        var runner = new ScriptedRunner()
            .On("Alpha/Ada", (_, _) =>
            {
                adaRuns++;
                return Task.FromResult(adaRuns == 1
                    ? new RunResult(false, reason, FailureClasses.Rate, details)
                    : RunResult.Ok);
            })
            .On("Alpha/Manager", (run, _) =>
            {
                wake ??= run.Prompt;
                return Task.FromResult(RunResult.Ok);
            });
        using var db = new TempDb();
        var clock = new DeliverableExpiryTests.ManualClock(Now);
        await using var engine = new BusEngine(new BusStore(db.ConnectionString, clock), runner,
            new BusOptions { SafetyPoll = TimeSpan.FromHours(1), IdleOffer = false });
        engine.TriggerClock = () => clock.GetUtcNow();
        await engine.CreateTeamAsync("Alpha", ct: Ct);
        await engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        await engine.StartAsync(Ct);

        var root = await engine.PersonTellAsync("Alpha", "Ada", "build it", ct: Ct);
        await Wait.UntilAsync(() => AdaFailed(db), "Ada's limited run ended");
        await engine.PersonTellAsync("Alpha", "Ada", "continue", root.Seq, Ct);
        await Wait.UntilAsync(() => PendingAda(db) == 1, "the tell is waiting");
        await engine.PumpPassAsync(Ct);
        // The Manager is on the same agent account (claude, default): its wake waits too, queued, not dropped.
        Assert.Equal(1, AdaRuns(db));
        Assert.Null(wake);
        using (var s = db.OpenStore()) Assert.Single(s.Pending("Alpha/Manager", started: false));

        clock.Now = retryAt;
        await engine.SweepTriggersAsync(clock.Now, Ct);
        await Wait.UntilAsync(() => AdaRuns(db) >= 2 && wake is not null, "Ada and the Manager start once the instant has passed");
        await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "the runs after the instant");
        Assert.Equal(2, adaRuns);
        Assert.Equal($"Ada's run failed: {reason}. It may run again from 2026-11-09 03:30:00 UTC. It did not hand back.", wake);
    }

    private static bool AdaFailed(TempDb db)
    {
        using var s = db.OpenStore();
        var ada = s.AllMembers().Single(m => m.Qualified == "Alpha/Ada");
        return s.Runs().Any(r => r.MemberId == ada.Id && r.State == "failed");
    }

    [Fact]
    public async Task AUsageLimitStillResumesOnce_AndATranscriptRateLimitDoesNotCount()
    {
        var retryAt = Now.AddMinutes(30);
        var details = new Dictionary<string, object?> { ["retryAfter"] = retryAt.ToString("O") };
        var runner = new ScriptedRunner().On("Alpha/Ada", (_, _) =>
            Task.FromResult(new RunResult(false, "the model's usage limit was reached; it said to come back at 2026-11-09 03:30 UTC",
                FailureClasses.Rate, details)));
        using var db = new TempDb();
        await using var engine = new BusEngine(db.OpenStore(), runner, new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false });
        await engine.CreateTeamAsync("Alpha", ct: Ct);
        await engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        await engine.StartAsync(Ct);
        var root = await engine.PersonTellAsync("Alpha", "Ada", "build it", ct: Ct);
        await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "Ada's limited run and the Manager's run");

        await engine.SweepTriggersAsync(Now, Ct);
        Assert.Equal(0, Resumes(db, root.Seq));
        await engine.SweepTriggersAsync(retryAt.AddSeconds(1), Ct);
        Assert.Equal(1, Resumes(db, root.Seq));
        using (var s = db.OpenStore())
        {
            var resume = s.Deliverable(root.Seq).Single(m => m.Payload.Contains($"\"{BusEngine.AutomaticResumeMarker}\":true"));
            // A stated reset: the resume is free (it does not count toward the cap).
            Assert.Contains("does not count toward the 6 automatic resumes", JsonDocument.Parse(resume.Payload).RootElement.GetProperty("text").GetString());
            Assert.Contains("usage limit", resume.Payload);
        }

        // A transcript rate limit in the same deliverable does not take a second automatic resume.
        var transcriptAt = retryAt.AddHours(1);
        using (var s = db.OpenStore())
        {
            s.Append(new NewMessage(MessageTypes.Failed,
                JsonSerializer.Serialize(new
                {
                    failureClass = FailureClasses.Rate,
                    reason = Reason(transcriptAt),
                    run = new { retryAfter = transcriptAt.ToString("O") },
                }), "Alpha/Ada", root.Seq));
        }
        await engine.SweepTriggersAsync(transcriptAt.AddSeconds(1), Ct);
        Assert.Equal(1, Resumes(db, root.Seq));
    }

    private static int AdaRuns(TempDb db)
    {
        using var s = db.OpenStore();
        var ada = s.AllMembers().Single(m => m.Qualified == "Alpha/Ada");
        return s.Runs().Count(r => r.MemberId == ada.Id);
    }

    private static int PendingAda(TempDb db)
    {
        using var s = db.OpenStore();
        return s.Pending("Alpha/Ada", started: false).Count;
    }

    private static int Resumes(TempDb db, long deliverable)
    {
        using var s = db.OpenStore();
        return s.Deliverable(deliverable).Count(m => m.Payload.Contains($"\"{BusEngine.AutomaticResumeMarker}\":true"));
    }
}
