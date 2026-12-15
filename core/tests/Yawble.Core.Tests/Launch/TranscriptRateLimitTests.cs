using System.Globalization;
using Yawble.Core.Bus;
using Yawble.Core.Launch;
using Xunit;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// A failed run whose transcript ends on a rate limit is that limit: the tail, Retry-After, and a time the gateway
/// already set. Transcript strings only.
/// </summary>
public class TranscriptRateLimitTests
{
    private static readonly DateTimeOffset Ended = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static TranscriptRate? Read(string? transcript, RunEnd end = RunEnd.Failed, int? exitCode = 1,
        bool hardLimit = false, bool refused = false, DateTimeOffset? gatewayUntil = null, DateTimeOffset? endedAt = null) =>
        TranscriptRateLimit.Read(transcript, end, exitCode, hardLimit, refused, gatewayUntil, endedAt ?? Ended);

    /// <summary>No readable time: the first unknown-reset wait (five minutes), marked not known so the bus escalates it.</summary>
    private static void AssertFirstUnknownWait(TranscriptRate? rate)
    {
        Assert.NotNull(rate);
        Assert.Equal(Ended.AddMinutes(5), rate.Until);
        Assert.False(rate.Known);
        Assert.Equal("rate limited; next run no sooner than 2026-06-01 12:05:00 UTC", rate.Reason);
    }

    [Theory]
    [InlineData("rate limited")]
    [InlineData("RATE LIMITED")]
    [InlineData("Error: rate limited")]
    [InlineData("you hit a rate limit")]
    [InlineData("rate_limit_exceeded")]
    [InlineData("RATE_LIMIT")]
    [InlineData("rate-limited")]
    [InlineData("HTTP/1.1 429 Too Many Requests")]
    [InlineData("Too Many Requests")]
    [InlineData("too many requests")]
    [InlineData("429")]
    [InlineData("Error: 429")]
    [InlineData("status code 429")]
    public void ATailThatIsARateLimit_WaitsTheFirstUnknownWaitWhenRetryAfterIsMissing(string line) =>
        AssertFirstUnknownWait(Read(line + "\n"));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \n\t\n")]
    public void AnEmptyTranscriptDoesNotCount(string? text) => Assert.Null(Read(text));

    [Theory]
    [InlineData(RunEnd.Completed, 0)]
    [InlineData(RunEnd.Completed, 1)]
    [InlineData(RunEnd.Timeout, 1)]
    [InlineData(RunEnd.Idle, 1)]
    [InlineData(RunEnd.Stopped, 1)]
    [InlineData(RunEnd.Interrupted, 1)]
    [InlineData(RunEnd.Credential, 1)]
    [InlineData(RunEnd.StartFailed, 1)]
    [InlineData(RunEnd.Failed, 0)]
    public void ExitZeroAndOtherEndingsDoNotCount(RunEnd end, int exitCode) =>
        Assert.Null(Read("rate limited\nRetry-After: 30\n", end, exitCode));

    [Fact]
    public void AHardLimitDoesNotCount() =>
        Assert.Null(Read("rate limited\n", hardLimit: true));

    [Fact]
    public void ASandboxRefusalDoesNotCount() =>
        Assert.Null(Read("HTTP/1.1 429 Too Many Requests\n", refused: true));

    [Fact]
    public void AFailedRunWhoseExitCodeWasNotReportedStillCounts() =>
        AssertFirstUnknownWait(Read("rate limited\n", exitCode: null));

    [Fact]
    public void ExitCodeTwoStillCounts() =>
        AssertFirstUnknownWait(Read("rate_limit\n", exitCode: 2));

    [Fact]
    public void ARateLimitOnlyEarlierThanANormalAnswerDoesNotCount()
    {
        var early = "HTTP/1.1 429 Too Many Requests\nrate limited\nRetry-After: 30\n";
        var answer = string.Join("\n", Enumerable.Repeat("The parser keeps the last line and writes it back.", 40));
        Assert.Null(Read(early + answer));
        Assert.Null(Read("Error: 429\nThe list is sorted and written out.\n"));
        Assert.Null(Read("processed 429 files and wrote the report.\n"));
        Assert.Null(Read("the count was 1429\n"));
        Assert.Null(Read("code 4290 was the build id\n"));
    }

    [Fact]
    public void RetryAfterSeconds_IsTheInstant()
    {
        var rate = Read("Error: rate limit reached\nRetry-After: 30\n");
        Assert.NotNull(rate);
        Assert.Equal(Ended.AddSeconds(30), rate.Until);
        Assert.Equal("rate limited; next run no sooner than 2026-06-01 12:00:30 UTC", rate.Reason);
    }

    [Fact]
    public void RetryAfterHttpDate_IsTheInstant()
    {
        var rate = Read("429 Too Many Requests\nRetry-After: Mon, 01 Jun 2026 12:10:00 GMT\n");
        Assert.NotNull(rate);
        Assert.Equal(new DateTimeOffset(2026, 6, 1, 12, 10, 0, TimeSpan.Zero), rate.Until);
        Assert.Equal("rate limited; next run no sooner than 2026-06-01 12:10:00 UTC", rate.Reason);
    }

    [Theory]
    [InlineData("soon")]
    [InlineData("-5")]
    [InlineData("99999999999999")]
    [InlineData("2000000000")]
    [InlineData("691201")]
    public void AnUnreadableRetryAfter_WaitsTheFirstUnknownWait(string value) =>
        AssertFirstUnknownWait(Read($"rate limited\nRetry-After: {value}\n"));

    [Fact]
    public void ARetryAfterUpToEightDays_IsReadable_APastDateOrBeyondIsNot()
    {
        var day = Read("rate limited\nRetry-After: 86400\n");
        Assert.NotNull(day);
        Assert.Equal(Ended.AddDays(1), day.Until);
        Assert.Equal("rate limited; next run no sooner than 2026-06-02 12:00:00 UTC", day.Reason);

        var dayAndASecond = Read("rate limited\nRetry-After: 86401\n");
        Assert.NotNull(dayAndASecond);
        Assert.Equal(Ended.AddSeconds(86401), dayAndASecond.Until);
        Assert.True(dayAndASecond.Known);

        var week = Read("rate limited\nRetry-After: 691200\n");
        Assert.NotNull(week);
        Assert.Equal(Ended.AddDays(8), week.Until);

        var date = Read("rate limited\nRetry-After: Wed, 03 Jun 2026 12:00:00 GMT\n");
        Assert.NotNull(date);
        Assert.Equal(Ended.AddDays(2), date.Until);

        AssertFirstUnknownWait(Read("rate limited\nRetry-After: Sun, 01 Jun 2025 12:00:00 GMT\n"));
        AssertFirstUnknownWait(Read("rate limited\nRetry-After: Wed, 10 Jun 2026 12:00:01 GMT\n"));
    }

    [Fact]
    public void TheLastRetryAfterInTheTailWins_AndAnEarlierOneOutsideTheTailDoesNot()
    {
        var last = Read("HTTP/1.1 429 Too Many Requests\nRetry-After: 10\nRetry-After: 45\n");
        Assert.NotNull(last);
        Assert.Equal(Ended.AddSeconds(45), last.Until);

        // The later applicable reset: an unreadable value after a readable one leaves the readable one.
        var readable = Read("rate limited\nRetry-After: 45\nRetry-After: soon\n");
        Assert.NotNull(readable);
        Assert.True(readable.Known);
        Assert.Equal(Ended.AddSeconds(45), readable.Until);

        var earlier = "Retry-After: 3600\n" + string.Join("\n", Enumerable.Repeat("still working", 40)) + "\nrate limited\n";
        AssertFirstUnknownWait(Read(earlier));
    }

    [Fact]
    public void AHeaderAndAShortRetrySentenceAfterTheMarkerStillCount()
    {
        var rate = Read("Error: 429\ncontent-type: application/json\nPlease try again later.\n");
        Assert.NotNull(rate);
        Assert.Equal(Ended.AddMinutes(5), rate.Until);
        Assert.False(rate.Known);
    }

    [Fact]
    public void CarriageReturnsAnsiAndALeadingMarkStillCount() =>
        AssertFirstUnknownWait(Read("\uFEFF\u001b[31mrate limited\u001b[0m\r\n"));

    [Fact]
    public void TheReasonIsUtcWhenTheRunEndedOnAnotherOffset()
    {
        var ended = new DateTimeOffset(2026, 6, 1, 8, 0, 0, TimeSpan.FromHours(-4));
        var rate = Read("rate limited\n", endedAt: ended);
        Assert.NotNull(rate);
        Assert.Equal(new DateTimeOffset(2026, 6, 1, 12, 5, 0, TimeSpan.Zero), rate.Until);
        Assert.Equal("rate limited; next run no sooner than 2026-06-01 12:05:00 UTC", rate.Reason);
    }

    [Fact]
    public void AGatewayTimeIsLeftAlone()
    {
        var gateway = Ended.AddHours(2);
        Assert.Null(Read("rate limited\nRetry-After: 30\n", gatewayUntil: gateway));
    }

    [Fact]
    public void TheBusKeepsARateLimitedReason_AndTheUsageLimitSentenceWhenTheGatewaySetTheTime()
    {
        var until = new DateTimeOffset(2026, 6, 1, 14, 5, 0, TimeSpan.Zero);
        var transcriptReason = "rate limited; next run no sooner than 2026-06-01 12:02:00 UTC";
        var fromTranscript = new LaunchOutcome("k", RunEnd.Failed, transcriptReason, null, [])
        {
            RateLimitedUntil = until,
        };
        var kept = SandboxAgentRunner.RateLimitedResult(fromTranscript);
        Assert.False(kept.Succeeded);
        Assert.Equal(FailureClasses.Rate, kept.FailureClass);
        Assert.Equal("rate", kept.FailureClass);
        Assert.Equal(transcriptReason, kept.Reason);
        Assert.Equal(until.ToString("O", CultureInfo.InvariantCulture), kept.Details!["retryAfter"]);

        var fromGateway = new LaunchOutcome("k", RunEnd.Failed, "the agent CLI exited with code 1", null, [])
        {
            RateLimitedUntil = until,
        };
        var usage = SandboxAgentRunner.RateLimitedResult(fromGateway);
        Assert.Equal(FailureClasses.Rate, usage.FailureClass);
        Assert.Equal("the model's usage limit was reached; it said to come back at 2026-06-01 14:05 UTC", usage.Reason);
        Assert.Equal(until.ToString("O", CultureInfo.InvariantCulture), usage.Details!["retryAfter"]);

        var contained = SandboxAgentRunner.RateLimitedResult(fromGateway with
        {
            Reason = "stopped: rate limited while the model answered",
        });
        Assert.Equal("stopped: rate limited while the model answered", contained.Reason);
    }

    [Fact]
    public void TheSameInstantFillsRetryAfter()
    {
        var rate = Read("rate limited\nRetry-After: 30\n");
        Assert.NotNull(rate);
        var outcome = new LaunchOutcome("k", RunEnd.Failed, rate.Reason, null, []) { RateLimitedUntil = rate.Until };
        Assert.Equal(rate.Until.ToString("O", CultureInfo.InvariantCulture), outcome.Details()["retryAfter"]);
        Assert.Equal(rate.Reason, SandboxAgentRunner.RateLimitedResult(outcome).Reason);
    }
}
