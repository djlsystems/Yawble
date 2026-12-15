using Yawble.Core.Bus;
using Yawble.Core.Launch;
using Xunit;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// Reading a limit's reset from what the seven agent CLIs and their providers send: headers, JSON bodies and printed
/// sentences. Every fixture is a sanitized string written here in the providers' known wording; nothing is called.
/// </summary>
public class UsageLimitEvidenceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
    private static readonly char Bom = (char)0xFEFF;

    private static UsageReset Headers(DateTimeOffset now, params (string Name, string Value)[] headers) =>
        UsageLimitEvidence.FromHeaders(headers.Select(h => new KeyValuePair<string, IEnumerable<string>>(h.Name, [h.Value])), now);

    private static UsageReset Headers(params (string Name, string Value)[] headers) => Headers(Now, headers);

    private static DateTimeOffset? Text(string text, DateTimeOffset? now = null, TimeZoneInfo? local = null) =>
        UsageLimitEvidence.FromText(text, now ?? Now, local ?? TimeZoneInfo.Utc)?.At;

    // ------------------------------------------------------------------ Codex headers

    [Fact]
    public void Codex_OnlyAFullWindowApplies_ItsResetAfterSecondsIsTheReset()
    {
        var r = Headers(("x-codex-primary-used-percent", "100"), ("x-codex-primary-reset-after-seconds", "600"),
            ("x-codex-secondary-used-percent", "40"), ("x-codex-secondary-reset-after-seconds", "90000"));
        Assert.Equal(Now.AddSeconds(600), r.At);
        Assert.True(r.Known);
        Assert.Equal(UsageLimitKinds.Usage, r.Kind);
    }

    [Fact]
    public void Codex_BothWindowsFull_TheLaterResetWins_ResetAtInUnixSeconds()
    {
        var r = Headers(("x-codex-primary-used-percent", "100"), ("x-codex-primary-reset-after-seconds", "600"),
            ("x-codex-secondary-used-percent", "100.0"), ("x-codex-secondary-reset-at", Now.AddHours(30).ToUnixTimeSeconds().ToString()));
        Assert.Equal(Now.AddHours(30), r.At);
        Assert.Equal(UsageLimitKinds.Usage, r.Kind);
    }

    [Fact]
    public void Codex_ResetAtBeatsAnEarlierResetAfterInTheSameWindow_AndMillisecondsRead()
    {
        var r = Headers(("x-codex-primary-used-percent", "100"), ("x-codex-primary-reset-at", Now.AddMinutes(20).ToUnixTimeMilliseconds().ToString()),
            ("x-codex-primary-reset-after-seconds", "60"));
        Assert.Equal(Now.AddMinutes(20), r.At);
    }

    [Fact]
    public void Codex_NoWindowFull_EveryWindowApplies_TheLaterIsARateReset()
    {
        var r = Headers(("x-codex-primary-used-percent", "30"), ("x-codex-primary-reset-after-seconds", "120"),
            ("x-codex-secondary-used-percent", "50"), ("x-codex-secondary-reset-after-seconds", "7200"));
        Assert.Equal(Now.AddSeconds(7200), r.At);
        Assert.Equal(UsageLimitKinds.Rate, r.Kind);
    }

    [Fact]
    public void Codex_HeaderNamesAnyCase_ValuesWithSpaces()
    {
        var r = Headers(("X-Codex-Primary-Used-Percent", " 100 "), ("X-CODEX-PRIMARY-RESET-AFTER-SECONDS", " 90 "));
        Assert.Equal(Now.AddSeconds(90), r.At);
        Assert.Equal(UsageLimitKinds.Usage, r.Kind);
    }

    [Theory]
    [InlineData("soon")]
    [InlineData("-5")]
    [InlineData("")]
    [InlineData("99999999")]
    public void Codex_AFullWindowWithAMalformedReset_IsAnUnknownUsageReset(string after)
    {
        var r = Headers(("x-codex-primary-used-percent", "100"), ("x-codex-primary-reset-after-seconds", after));
        Assert.Null(r.At);
        Assert.False(r.Known);
        Assert.Equal(UsageLimitKinds.Usage, r.Kind);
    }

    [Fact]
    public void Codex_APastResetAtIsNow_AndOneWeeksAwayIsNotBelieved()
    {
        Assert.Equal(Now, Headers(("x-codex-primary-used-percent", "100"), ("x-codex-primary-reset-at", Now.AddHours(-1).ToUnixTimeSeconds().ToString())).At);
        Assert.Null(Headers(("x-codex-primary-used-percent", "100"), ("x-codex-primary-reset-at", Now.AddDays(30).ToUnixTimeSeconds().ToString())).At);
    }

    // ------------------------------------------------------------------ other headers

    [Fact]
    public void RetryAfter_SecondsAndHttpDate_ForAnyCli()
    {
        Assert.Equal(Now.AddSeconds(120), Headers(("Retry-After", "120")).At);
        Assert.Equal(Now.AddMinutes(10), Headers(("retry-after", "Mon, 14 Dec 2026 12:10:00 GMT")).At);
        Assert.Null(Headers(("Retry-After", "soon")).At);
        Assert.Equal(UsageLimitKinds.Rate, Headers(("Retry-After", "120")).Kind);
    }

    [Theory]
    [InlineData("86400", true)]
    [InlineData("86401", true)]
    [InlineData("172800", true)]
    [InlineData("691200", true)]
    [InlineData("691201", false)]
    [InlineData("-1", false)]
    [InlineData("1e400", false)]
    [InlineData("NaN", false)]
    public void RetryAfter_IsBelievedUpToTheSharedCeiling(string value, bool believed)
    {
        var at = Headers(("Retry-After", value)).At;
        if (believed) Assert.Equal(Now.AddSeconds(double.Parse(value, System.Globalization.CultureInfo.InvariantCulture)), at);
        else Assert.Null(at);
    }

    [Fact]
    public void RetryAfter_HttpDateUpToTheCeiling_AndOneSecondBeyondIsNot()
    {
        Assert.Equal(Now.AddDays(8), Headers(("Retry-After", Now.AddDays(8).ToString("R"))).At);
        Assert.Null(Headers(("Retry-After", Now.AddDays(8).AddSeconds(1).ToString("R"))).At);
        Assert.Null(Headers(("Retry-After", Now.AddSeconds(-1).ToString("R"))).At);
    }

    [Fact]
    public void RetryAfter_CeilingIsOneConstantAcrossTheReaders()
    {
        Assert.Equal(UsageLimitEvidence.MaxReset, UsageLimitEvidence.MaxRetryAfter);
        Assert.Equal(UsageLimitEvidence.MaxRetryAfter, TranscriptRateLimit.MaxReadableWait);
    }

    [Fact]
    public void Claude_UnifiedReset_RejectedIsTheUsageLimit_LaterThanRetryAfter()
    {
        var r = Headers(("anthropic-ratelimit-unified-status", "rejected"),
            ("anthropic-ratelimit-unified-reset", Now.AddHours(3).ToUnixTimeSeconds().ToString()), ("retry-after", "30"));
        Assert.Equal(Now.AddHours(3), r.At);
        Assert.Equal(UsageLimitKinds.Usage, r.Kind);
    }

    private static string Unix(DateTimeOffset t) => t.ToUnixTimeSeconds().ToString();

    private static UsageReset Rejected(string? claim, DateTimeOffset? h5, DateTimeOffset? d7, DateTimeOffset? unified = null, DateTimeOffset? overage = null)
    {
        var h = new List<(string, string)> { ("anthropic-ratelimit-unified-status", "rejected") };
        if (claim is not null) h.Add(("anthropic-ratelimit-unified-representative-claim", claim));
        if (h5 is { } a) h.Add(("anthropic-ratelimit-unified-5h-reset", Unix(a)));
        if (d7 is { } b) h.Add(("anthropic-ratelimit-unified-7d-reset", Unix(b)));
        if (unified is { } u) h.Add(("anthropic-ratelimit-unified-reset", Unix(u)));
        if (overage is { } o) h.Add(("anthropic-ratelimit-unified-overage-reset", Unix(o)));
        return Headers(h.ToArray());
    }

    [Theory]
    [InlineData("five_hour", 3)]
    [InlineData("FIVE_HOUR", 3)]
    [InlineData("5h", 3)]
    [InlineData("seven_day", 50)]
    [InlineData("seven_day_opus", 50)]
    [InlineData("7d", 50)]
    public void Claude_Rejected_TheRepresentativeWindowsResetIsTheWait(string claim, int hours)
    {
        var r = Rejected(claim, Now.AddHours(3), Now.AddHours(50), unified: Now.AddHours(10));
        Assert.Equal(Now.AddHours(hours), r.At);
        Assert.Equal(UsageLimitKinds.Usage, r.Kind);
    }

    [Fact]
    public void Claude_Rejected_OverageClaimReadsTheOverageReset()
    {
        Assert.Equal(Now.AddHours(70), Rejected("overage", Now.AddHours(3), Now.AddHours(50), overage: Now.AddHours(70)).At);
    }

    [Fact]
    public void Claude_Rejected_NoOrUnknownClaim_FallsBackToTheUnifiedReset_ThenTheLaterWindow()
    {
        Assert.Equal(Now.AddHours(10), Rejected(null, Now.AddHours(3), Now.AddHours(50), unified: Now.AddHours(10)).At);
        Assert.Equal(Now.AddHours(10), Rejected("mystery", Now.AddHours(3), Now.AddHours(50), unified: Now.AddHours(10)).At);
        Assert.Equal(Now.AddHours(50), Rejected(null, Now.AddHours(3), Now.AddHours(50)).At);
        Assert.Equal(Now.AddHours(3), Rejected("seven_day", Now.AddHours(3), null).At);
    }

    [Fact]
    public void Claude_Rejected_AGarbledRepresentativeReset_FallsBack()
    {
        var r = Headers(("anthropic-ratelimit-unified-status", "rejected"), ("anthropic-ratelimit-unified-representative-claim", "five_hour"),
            ("anthropic-ratelimit-unified-5h-reset", "soon"), ("anthropic-ratelimit-unified-reset", Unix(Now.AddHours(4))));
        Assert.Equal(Now.AddHours(4), r.At);
    }

    [Fact]
    public void Claude_Rejected_PastWindowIsNow_BeyondTheCeilingIsNotBelieved_MixedCaseNames()
    {
        Assert.Equal(Now, Rejected("five_hour", Now.AddHours(-2), null).At);
        Assert.Null(Rejected("seven_day", null, Now.AddDays(8).AddSeconds(1)).At);
        Assert.Equal(Now.AddDays(8), Rejected("seven_day", null, Now.AddDays(8)).At);
        var r = Headers(("Anthropic-RateLimit-Unified-Status", "REJECTED"), ("ANTHROPIC-RATELIMIT-UNIFIED-REPRESENTATIVE-CLAIM", "Seven_Day"),
            ("Anthropic-Ratelimit-Unified-7D-Reset", Unix(Now.AddHours(60))), ("anthropic-ratelimit-unified-5h-reset", Unix(Now.AddHours(1))));
        Assert.Equal(Now.AddHours(60), r.At);
        Assert.Equal(UsageLimitKinds.Usage, r.Kind);
    }

    [Fact]
    public void Claude_NotRejected_WindowResetsAreNotUsed()
    {
        var r = Headers(("anthropic-ratelimit-unified-status", "allowed_warning"), ("anthropic-ratelimit-unified-5h-reset", Unix(Now.AddHours(3))));
        Assert.Null(r.At);
        Assert.Equal(UsageLimitKinds.Rate, r.Kind);
    }

    private static string Iso(DateTimeOffset t) => t.ToString("yyyy-MM-dd'T'HH':'mm':'ss'Z'");

    [Fact]
    public void ApiKey_TheLatestExhaustedFamilyIsTheWait()
    {
        var r = Headers(("anthropic-ratelimit-requests-remaining", "0"), ("anthropic-ratelimit-requests-reset", Iso(Now.AddSeconds(20))),
            ("anthropic-ratelimit-tokens-remaining", "0"), ("anthropic-ratelimit-tokens-reset", Iso(Now.AddSeconds(45))),
            ("anthropic-ratelimit-input-tokens-remaining", "900"), ("anthropic-ratelimit-input-tokens-reset", Iso(Now.AddSeconds(600))));
        Assert.Equal(Now.AddSeconds(45), r.At);
        Assert.Equal(UsageLimitKinds.Rate, r.Kind);
    }

    [Fact]
    public void ApiKey_WithoutRemaining_TheLatestResetPresentIsTheWait()
    {
        var r = Headers(("anthropic-ratelimit-requests-reset", Iso(Now.AddSeconds(20))), ("Anthropic-RateLimit-Output-Tokens-Reset", Iso(Now.AddSeconds(70))));
        Assert.Equal(Now.AddSeconds(70), r.At);
    }

    [Fact]
    public void ApiKey_NothingExhausted_AndRemainingStated_IsNoReading_PastIsNow_GarbageIgnored()
    {
        Assert.Null(Headers(("anthropic-ratelimit-requests-remaining", "5"), ("anthropic-ratelimit-requests-reset", Iso(Now.AddSeconds(20)))).At);
        Assert.Equal(Now, Headers(("anthropic-ratelimit-tokens-remaining", "0"), ("anthropic-ratelimit-tokens-reset", Iso(Now.AddSeconds(-30)))).At);
        Assert.Null(Headers(("anthropic-ratelimit-tokens-remaining", "0"), ("anthropic-ratelimit-tokens-reset", "tomorrow")).At);
        Assert.Null(Headers(("anthropic-ratelimit-tokens-remaining", "0"), ("anthropic-ratelimit-tokens-reset", Iso(Now.AddDays(9)))).At);
        Assert.Equal(Now.AddSeconds(20), Headers(("anthropic-ratelimit-requests-remaining", "0"), ("anthropic-ratelimit-requests-reset", Iso(Now.AddSeconds(20))),
            ("anthropic-ratelimit-tokens-remaining", "0"), ("anthropic-ratelimit-tokens-reset", "garbled")).At);
    }

    [Fact]
    public void ApiKey_LaterThanRetryAfterWins()
    {
        var r = Headers(("retry-after", "10"), ("anthropic-ratelimit-requests-remaining", "0"), ("anthropic-ratelimit-requests-reset", Iso(Now.AddSeconds(30))));
        Assert.Equal(Now.AddSeconds(30), r.At);
    }

    [Fact]
    public void XRatelimitReset_DurationsRead()
    {
        Assert.Equal(Now.AddSeconds(90), Headers(("x-ratelimit-reset-requests", "1m30s")).At);
        Assert.Equal(Now.AddSeconds(2), Headers(("x-ratelimit-reset-tokens", "2s"), ("x-ratelimit-reset-requests", "6ms")).At);
    }

    [Fact]
    public void NoHeaderSaysAnything_IsAnUnknownRateReset()
    {
        var r = Headers(("content-type", "application/json"));
        Assert.Equal(UsageReset.Unknown(UsageLimitKinds.Rate), r);
    }

    // ------------------------------------------------------------------ bodies

    private static string CodexBody(string fields) =>
        "{\"error\":{\"type\":\"usage_limit_reached\",\"message\":\"The usage limit has been reached\",\"plan_type\":\"plus\"" + fields + "}}";

    [Fact]
    public void CodexBody_ResetsInSecondsAndResetsAt_TheLaterWins()
    {
        var r = UsageLimitEvidence.FromBody(CodexBody($",\"resets_in_seconds\":600,\"resets_at\":{Now.AddMinutes(20).ToUnixTimeSeconds()}"), Now)!;
        Assert.Equal(Now.AddMinutes(20), r.At);
        Assert.True(r.Known);
        Assert.Equal(UsageLimitKinds.Usage, r.Kind);
        Assert.Equal(Now.AddHours(1), UsageLimitEvidence.FromBody(CodexBody($",\"resets_in_seconds\":3600,\"resets_at\":{Now.AddMinutes(20).ToUnixTimeSeconds()}"), Now)!.At);
    }

    [Fact]
    public void CodexBody_AfterABomWarningInfoAndAnEmptyObject()
    {
        var text = Bom + "WARNING: proceeding, even though we could not update PATH\n[INFO] retrying request\n{}\n"
            + CodexBody(",\"resets_in_seconds\":120");
        Assert.Equal(Now.AddSeconds(120), UsageLimitEvidence.FromBody(text, Now)!.At);
    }

    [Theory]
    [InlineData(",\"resets_in_seconds\":\"soon\"")]
    [InlineData(",\"resets_in_seconds\":-1")]
    [InlineData(",\"resets_in_seconds\":99999999")]
    [InlineData(",\"resets_at\":\"tomorrow\"")]
    [InlineData("")]
    public void CodexBody_MalformedOrMissingReset_IsAnUnknownUsageReset(string fields)
    {
        var r = UsageLimitEvidence.FromBody(CodexBody(fields), Now)!;
        Assert.Null(r.At);
        Assert.False(r.Known);
        Assert.Equal(UsageLimitKinds.Usage, r.Kind);
    }

    [Theory]
    [InlineData("{\"error\":{\"type\":\"usage_limit_reached\",")]
    [InlineData("not json at all")]
    [InlineData("{\"ok\":true}")]
    [InlineData("")]
    public void Body_TruncatedOrUnrelated_IsNoReading(string text) => Assert.Null(UsageLimitEvidence.FromBody(text, Now));

    [Fact]
    public void Claude_RateLimitErrorBody_IsAnUnknownRateReset()
    {
        var r = UsageLimitEvidence.FromBody("{\"type\":\"error\",\"error\":{\"type\":\"rate_limit_error\",\"message\":\"This request would exceed the rate limit for your organization.\"}}", Now)!;
        Assert.Equal(UsageReset.Unknown(UsageLimitKinds.Rate), r);
    }

    [Fact]
    public void Antigravity_ResourceExhaustedQuota_RetryDelayAndMessage_TheLaterWins()
    {
        var body = "{\"error\":{\"code\":429,\"message\":\"You exceeded your current quota, please check your plan and billing details. Please retry in 41.5s.\","
            + "\"status\":\"RESOURCE_EXHAUSTED\",\"details\":[{\"@type\":\"type.googleapis.com/google.rpc.RetryInfo\",\"retryDelay\":\"41s\"}]}}";
        var r = UsageLimitEvidence.FromBody(body, Now)!;
        Assert.Equal(Now.AddSeconds(41), r.At);
        Assert.Equal(UsageLimitKinds.Usage, r.Kind);
    }

    [Fact]
    public void GrokUnified_ErrorAsAString_NamesTheSpendingLimit()
    {
        var r = UsageLimitEvidence.FromBody("{\"code\":\"Some resource has been exhausted\",\"error\":\"Your team has used all available credits or reached its monthly spending limit.\"}", Now)!;
        Assert.Equal(UsageReset.Unknown(UsageLimitKinds.Usage), r);
    }

    [Fact]
    public void YawbleAgent_A429BodyWithRetryAfter()
    {
        var r = UsageLimitEvidence.FromBody("{\"error\":{\"code\":\"rate_limited\",\"message\":\"Too many requests\",\"retry_after\":30}}", Now)!;
        Assert.Equal(Now.AddSeconds(30), r.At);
        Assert.Equal(UsageLimitKinds.Rate, r.Kind);
    }

    // ------------------------------------------------------------------ sentences

    [Theory]
    [InlineData("You've hit your usage limit. Upgrade to Pro, or try again in 2 days 3 hours 4 minutes.", 2 * 86400 + 3 * 3600 + 4 * 60)]
    [InlineData("Please retry in 41.5s.", 41.5)]
    [InlineData("Sorry, you have been rate-limited. Please wait 41 seconds before trying again.", 41)]
    [InlineData("rate limit exceeded, retry in 1m30s", 90)]
    [InlineData("TRY AGAIN IN 10 MINUTES", 600)]
    [InlineData("try   again in  2h 13m", 2 * 3600 + 13 * 60)]
    [InlineData("Usage limit reached; resets in 3 hours and 12 minutes", 3 * 3600 + 12 * 60)]
    [InlineData("You have exhausted your capacity on this model. Your quota will reset after 3h20m", 3 * 3600 + 20 * 60)]
    [InlineData("Quota exceeded. It will reset after about 45 minutes", 45 * 60)]
    public void Relative(string text, double seconds) => Assert.Equal(Now.AddSeconds(seconds), Text(text));

    [Fact]
    public void Claude_UnixStampAfterThePipe_SecondsOrMilliseconds()
    {
        var at = Now.AddHours(2);
        Assert.Equal(at, Text($"Claude AI usage limit reached|{at.ToUnixTimeSeconds()}"));
        Assert.Equal(at, Text($"Claude AI usage limit reached|{at.ToUnixTimeMilliseconds()}"));
        Assert.Equal(Now, Text($"Claude AI usage limit reached|{Now.AddHours(-2).ToUnixTimeSeconds()}"));
    }

    [Fact]
    public void Iso_AndRetryAfterLines()
    {
        Assert.Equal(Now.AddMinutes(30), Text("rate limited until 2026-12-14T12:30:00Z"));
        Assert.Equal(Now.AddSeconds(30), Text("Retry-After: 30"));
        Assert.Equal(Now.AddMinutes(10), Text("Retry-After: Mon, 14 Dec 2026 12:10:00 GMT"));
        Assert.Null(Text("Retry-After: soon"));
        Assert.Null(Text("Retry-After: -5"));
        Assert.Equal(Now.AddSeconds(172800), Text("Retry-After: 172800"));
        Assert.Null(Text("Retry-After: 691201"));
    }

    [Fact]
    public void Clock_WithZone_InThatZone()
    {
        Assert.Equal(new DateTimeOffset(2026, 12, 14, 15, 0, 0, TimeSpan.Zero), Text("5-hour limit reached - resets 3pm (UTC)"));
        Assert.Equal(new DateTimeOffset(2026, 12, 14, 20, 0, 0, TimeSpan.Zero), Text("5-hour limit reached - resets 3pm (America/New_York)"));
        Assert.Equal(new DateTimeOffset(2026, 12, 14, 9, 30, 0, TimeSpan.Zero).AddDays(1), Text("rate limit; try again at 09:30 UTC"));
    }

    [Fact]
    public void Clock_WithoutZone_IsTheLocalZone()
    {
        var plus2 = TimeZoneInfo.CreateCustomTimeZone("Fixture+2", TimeSpan.FromHours(2), "Fixture+2", "Fixture+2");
        Assert.Equal(new DateTimeOffset(2026, 12, 14, 13, 0, 0, TimeSpan.Zero), Text("Usage limit reached. resets 3pm", local: plus2));
        Assert.Equal(new DateTimeOffset(2026, 12, 14, 13, 4, 0, TimeSpan.Zero), Text("try again at 3:04 PM", local: plus2));
    }

    [Fact]
    public void Clock_AlreadyPassedToday_IsTomorrow_PastMidnight()
    {
        var late = new DateTimeOffset(2026, 12, 14, 23, 30, 0, TimeSpan.Zero);
        Assert.Equal(new DateTimeOffset(2026, 12, 15, 0, 0, 0, TimeSpan.Zero), Text("usage limit reached, resets 12am", late));
        Assert.Equal(new DateTimeOffset(2026, 12, 15, 0, 15, 0, TimeSpan.Zero), Text("usage limit reached, resets 12:15am", late));
        Assert.Equal(new DateTimeOffset(2026, 12, 15, 9, 0, 0, TimeSpan.Zero), Text("usage limit reached, resets 9am"));
    }

    [Fact]
    public void Clock_WithDate_WithAndWithoutYear()
    {
        Assert.Equal(new DateTimeOffset(2026, 12, 15, 15, 4, 0, TimeSpan.Zero), Text("You've hit your usage limit. Try again at Dec 15th, 2026 3:04 PM."));
        Assert.Equal(new DateTimeOffset(2026, 12, 15, 1, 0, 0, TimeSpan.Zero), Text("usage limit; will reset at Dec 15 1am UTC"));
        // A date without a year that has passed is next year's, which is too far off to believe.
        Assert.Null(Text("usage limit; will reset at Dec 13 1am UTC"));
    }

    [Fact]
    public void Clock_InAnHourAZoneSkips_IsTheNextDays()
    {
        var beforeSpring = new DateTimeOffset(2027, 3, 14, 6, 0, 0, TimeSpan.Zero); // 01:00 in New York, the day 02:00 is skipped
        Assert.Equal(new DateTimeOffset(2027, 3, 15, 6, 30, 0, TimeSpan.Zero), Text("usage limit reached, resets 2:30am (America/New_York)", beforeSpring));
    }

    [Theory]
    [InlineData("usage limit reached, resets 3pm (Mars/Olympus_Mons)")]
    [InlineData("usage limit reached, resets 25:00")]
    [InlineData("usage limit reached, try again at 3")]
    [InlineData("usage limit reached, try again later")]
    [InlineData("usage limit reached, resets on Jan 1")]
    public void Clock_UnknownZoneOrNoTime_IsAnUnknownUsageReset(string text)
    {
        var r = UsageLimitEvidence.FromText(text, Now, TimeZoneInfo.Utc)!;
        Assert.Equal(UsageReset.Unknown(UsageLimitKinds.Usage), r);
    }

    [Fact]
    public void SeveralTimes_TheLaterWins()
    {
        Assert.Equal(new DateTimeOffset(2026, 12, 14, 15, 0, 0, TimeSpan.Zero), Text("Retry-After: 300\nusage limit reached, resets 3pm (UTC)\nor try again in 5 minutes"));
    }

    [Theory]
    [InlineData("USAGE   LIMIT REACHED", UsageLimitKinds.Usage)]
    [InlineData("usage_limit", UsageLimitKinds.Usage)]
    [InlineData("Usage-Limit", UsageLimitKinds.Usage)]
    [InlineData("Your team has reached its monthly spending limit.", UsageLimitKinds.Usage)]
    [InlineData("You have exceeded your premium request allowance.", UsageLimitKinds.Usage)]
    [InlineData("insufficient_quota", UsageLimitKinds.Usage)]
    [InlineData("You have exhausted your capacity on this model.", UsageLimitKinds.Usage)]
    [InlineData("You have EXHAUSTED  your capacity", UsageLimitKinds.Usage)]
    [InlineData("Rate Limit", UsageLimitKinds.Rate)]
    [InlineData("rate-limited", UsageLimitKinds.Rate)]
    [InlineData("TOO MANY REQUESTS", UsageLimitKinds.Rate)]
    [InlineData("RESOURCE_EXHAUSTED", UsageLimitKinds.Rate)]
    public void CaseAndSpaceVariants_Classify(string text, string kind) =>
        Assert.Equal(kind, UsageLimitEvidence.FromText(text, Now, TimeZoneInfo.Utc)!.Kind);

    [Theory]
    [InlineData("the build finished")]
    [InlineData("")]
    public void NoLimit_IsNoReading(string text) => Assert.Null(UsageLimitEvidence.FromText(text, Now, TimeZoneInfo.Utc));

    // ------------------------------------------------------------------ copilot quota wording (not from a real capture)

    [Theory]
    [InlineData("You've reached your monthly chat messages quota.")]
    [InlineData("Error: YOU HAVE REACHED YOUR MONTHLY CHAT MESSAGES QUOTA")]
    [InlineData("monthly chat message quota reached")]
    [InlineData("Copilot: no quota remaining")]
    [InlineData("No Quota Left for this account")]
    [InlineData("error: no_quota_remaining")]
    public void CopilotQuotaWording_IsAUsageLimit(string text)
    {
        Assert.True(UsageLimitEvidence.NamesAUsageLimit(text));
        var reading = UsageLimitEvidence.FromText(text, Now, TimeZoneInfo.Utc);
        Assert.NotNull(reading);
        Assert.Equal(UsageLimitKinds.Usage, reading!.Kind);
        Assert.False(reading.Known);
    }

    [Theory]
    [InlineData("write failed: disk quota for user build is low")]
    [InlineData("the quota file was updated")]
    [InlineData("quota check passed, 5 remaining")]
    [InlineData("monthly report generated; quota unchanged")]
    [InlineData("monthly one two three four five quota")]
    [InlineData("there is no quota to remaining configure")]
    public void OrdinaryQuotaMentions_AreNotAUsageLimit(string text)
    {
        Assert.False(UsageLimitEvidence.NamesAUsageLimit(text));
        Assert.Null(UsageLimitEvidence.FromText(text, Now, TimeZoneInfo.Utc));
    }

    [Fact]
    public void RateLimitWithQuotaWord_StaysARateLimit()
    {
        var reading = UsageLimitEvidence.FromText("429 per-minute rate limit, quota window 60s", Now, TimeZoneInfo.Utc);
        Assert.Equal(UsageLimitKinds.Rate, reading!.Kind);
    }

    [Fact]
    public void CopilotQuotaWording_MaskingIsUnchanged()
    {
        var kept = UsageLimitEvidence.Evidence("monthly chat messages quota reached for Bearer FAKEtokenvalue123", null)!;
        Assert.Equal("monthly chat messages quota reached for <redacted>", kept);
    }

    // ------------------------------------------------------------------ evidence

    [Fact]
    public void Evidence_MasksBeforeItCuts()
    {
        var secret = "FAKE-secret-value-1234";
        var text = new string('a', 230) + " sk-FAKEabcdefghijklmnop " + secret + "\u0007 tail";
        var kept = UsageLimitEvidence.Evidence(text, [secret])!;
        Assert.DoesNotContain("sk-", kept);
        Assert.DoesNotContain("FAKE", kept);
        Assert.True(kept.Length <= UsageLimitEvidence.MaxEvidence + 1);
        Assert.EndsWith("…", kept);

        var bearer = UsageLimitEvidence.Evidence("429 rate limited for Bearer FAKEtokenvalue123 and " + secret, [secret])!;
        Assert.Equal("429 rate limited for <redacted> and <redacted>", bearer);
    }

    [Fact]
    public void Evidence_OfNothing_IsNull() => Assert.Null(UsageLimitEvidence.Evidence(" \n\t"));

    // ------------------------------------------------------------------ transcripts, per CLI

    private static TranscriptRate? Transcript(string text) =>
        TranscriptRateLimit.Read(text, RunEnd.Failed, 1, false, false, null, Now, TimeZoneInfo.Utc, ["FAKE-secret-value-1234"]);

    public static TheoryData<string, string, double?, string> Clis => new()
    {
        // cli, transcript, seconds to the reset (null: none stated), kind
        { "claude", $"working...\nClaude AI usage limit reached|{Now.AddHours(2).ToUnixTimeSeconds()}", 7200, UsageLimitKinds.Usage },
        { "claude", "5-hour limit reached - resets 3pm (UTC)\n/upgrade to increase your usage limit.", 3 * 3600, UsageLimitKinds.Usage },
        { "codex", "You've hit your usage limit. Upgrade to Pro, or try again in 2 days 3 hours 4 minutes.", 2 * 86400 + 3 * 3600 + 4 * 60, UsageLimitKinds.Usage },
        { "codex", Bom + "WARNING: proceeding\nERROR: usage limit\n" + CodexBody(",\"resets_in_seconds\":900"), 900, UsageLimitKinds.Usage },
        { "copilot", "Sorry, you have been rate-limited. Please wait 41 seconds before trying again.", 41, UsageLimitKinds.Rate },
        { "copilot", "You have exceeded your premium request allowance. It resets on Jan 1.", null, UsageLimitKinds.Usage },
        { "grok", "Error: 429 Too Many Requests: Your team has reached its monthly spending limit.", null, UsageLimitKinds.Usage },
        { "grok-unified", "Error: rate limit exceeded\nRetry-After: 120", 120, UsageLimitKinds.Rate },
        { "antigravity", "[API Error: You exceeded your current quota, please check your plan and billing details.]\n"
            + "{\"error\":{\"code\":429,\"message\":\"Please retry in 41.5s.\",\"status\":\"RESOURCE_EXHAUSTED\"}}", 41.5, UsageLimitKinds.Usage },
        { "yawble-agent", "Yawble Cloud: rate limited. Please retry in 30s. Bearer FAKE-secret-value-1234", 30, UsageLimitKinds.Rate },
    };

    [Theory]
    [MemberData(nameof(Clis))]
    public void EveryCli_TranscriptEnding_ReadsItsResetAndKind(string cli, string transcript, double? seconds, string kind)
    {
        var rate = Transcript(transcript);
        Assert.True(rate is not null, cli);
        Assert.Equal(kind, rate.Kind);
        Assert.Equal(seconds is not null, rate.Known);
        Assert.Equal(seconds is { } s ? Now.AddSeconds(s) : Now + TranscriptRateLimit.DefaultWait, rate.Until);
        Assert.NotNull(rate.Evidence);
        Assert.DoesNotContain("FAKE-secret", rate.Evidence);
    }
}
