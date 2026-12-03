using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Link;
using Yawble.Core.Policy;
using Yawble.Core.Stats;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Stats;

/// <summary>
/// Verify of stats.workSeries and what the cloud site sends it: every range the cloud's page asks
/// (rangeFor's spans, each bucket, in many zones and at awkward moments) and every cap the site allows is taken by the
/// real core through UiRpc (its from/to parsing and its 1000-bucket cap), not only by fakes; DST and boundary bucketing
/// as properties over whole years in zones with 30-minute and midnight changes; runs split across boundaries and
/// running ones up to now; Test and skipped script runs left out; bad inputs a bad_params error and never a crash; the
/// Work statistics group's bypass inputs (WorkStats, "true", 1, missing) all off. Fakes only: temp database, fake clock.
/// </summary>
public class WorkSeriesVerifyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static TimeZoneInfo Zone(string iana) => IanaZones.Find(iana) ?? throw new InvalidOperationException($"no zone {iana}");

    private static DateTimeOffset U(string iso) => DateTimeOffset.Parse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    /// <summary>The cloud's Iso (server/WorkSeries.cs): UTC to the second with Z.</summary>
    private static string CloudIso(DateTimeOffset at) => at.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>The cloud's MaxSpan per bucket (server/WorkSeries.cs).</summary>
    private static TimeSpan CloudMaxSpan(string bucket) => bucket switch
    {
        "day" or "week" => TimeSpan.FromDays(400),
        "month" => TimeSpan.FromDays(800),
        _ => TimeSpan.FromDays(3653),
    };

    /// <summary>
    /// web/src/workChart.js rangeFor in the viewer's zone: from a whole bucket at local midnight (day: 30 days, week: 26
    /// weeks from a Monday, month: 24 months, quarter: 12 quarters, year: 10 years), to now.
    /// </summary>
    private static (DateTimeOffset From, DateTimeOffset To, int Periods) RangeFor(string bucket, DateTimeOffset now, TimeZoneInfo zone)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var (date, periods) = bucket switch
        {
            "week" => (today.AddDays(-(((int)today.DayOfWeek + 6) % 7) - 25 * 7), 26),
            "month" => (new DateOnly(today.Year, today.Month, 1).AddMonths(-23), 24),
            "quarter" => (new DateOnly(today.Year, today.Month - (today.Month - 1) % 3, 1).AddMonths(-33), 12),
            "year" => (new DateOnly(today.Year - 9, 1, 1), 10),
            _ => (today.AddDays(-29), 30),
        };
        // Now exactly on the start of a period: that period has not begun yet, one fewer.
        if (WorkSeries.Boundaries(now, now, bucket, zone)[0] == now) periods--;
        return (WorkSeries.LocalMidnight(date, zone), now, periods);
    }

    public static readonly string[] Buckets = ["day", "week", "month", "quarter", "year"];

    /// <summary>Zones with whole-hour, half-hour and 45-minute offsets, DST at midnight, a 30-minute DST, the date line.</summary>
    public static readonly string[] Zones =
    [
        "UTC", "Europe/London", "America/New_York", "America/Los_Angeles", "Australia/Sydney", "Australia/Lord_Howe", "Asia/Kolkata",
        "Asia/Kathmandu", "Pacific/Chatham", "America/Havana", "America/Santiago", "Pacific/Kiritimati", "Pacific/Pago_Pago",
        "America/Argentina/Buenos_Aires", "Etc/GMT+5", "Asia/Tehran", "America/St_Johns",
    ];

    /// <summary>Awkward nows: DST change days, year and month ends, a leap day, a Monday's first second, the cap's last second.</summary>
    public static readonly string[] Nows =
    [
        "2026-12-02T20:00:00Z", "2026-03-29T00:30:00Z", "2026-03-29T01:30:00Z", "2026-10-25T00:30:00Z", "2026-11-01T06:30:00Z",
        "2026-12-31T23:59:59Z", "2027-01-01T00:00:01Z", "2028-02-29T12:00:00Z", "2028-12-31T23:59:59Z", "2026-11-16T00:00:01Z",
        "2026-04-05T15:59:59Z", "2026-09-27T14:00:00Z", "2026-06-30T23:59:59Z",
    ];

    public static TheoryData<string, string> BucketsByZone()
    {
        var d = new TheoryData<string, string>();
        foreach (var b in Buckets) foreach (var z in Zones) d.Add(b, z);
        return d;
    }

    // ------------------------------------------------------------------ the cloud's ranges, end to end through the real core

    [Theory]
    [MemberData(nameof(BucketsByZone))]
    public async Task EveryCloudRange_IsTakenByTheRealCore_WithItsPeriods(string bucket, string tz)
    {
        await using var rig = await Rig.CreateAsync("Alpha:Ada");
        var zone = Zone(tz);
        foreach (var nowText in Nows)
        {
            var now = U(nowText);
            var (from, to, periods) = RangeFor(bucket, now, zone);
            var fromText = CloudIso(from);
            var toText = CloudIso(to);
            // Within the site's cap for the bucket, so the site sends it.
            Assert.True(to - from <= CloudMaxSpan(bucket), $"{bucket} {tz} {nowText}: {to - from} over the cap");
            // The cloud's Query.Params(), exactly.
            var answer = await rig.Rpc.DispatchAsync("stats.workSeries", new JsonObject
            {
                ["filter"] = new JsonObject(), ["bucket"] = bucket, ["from"] = fromText, ["to"] = toText, ["tz"] = tz,
            }, Ct);
            var starts = answer!["buckets"]!.AsArray().Select(b => b!["start"]!.GetValue<string>()).ToList();
            Assert.Equal(bucket, answer["bucket"]!.GetValue<string>());
            Assert.Equal(fromText, starts[0]);
            Assert.Equal(periods, starts.Count);
            Assert.True(U(answer["end"]!.GetValue<string>()) >= to);
        }
    }

    [Theory]
    [MemberData(nameof(BucketsByZone))]
    public async Task EveryCapTheSiteAllows_IsTakenByTheRealCore(string bucket, string tz)
    {
        await using var rig = await Rig.CreateAsync("Alpha:Ada");
        foreach (var fromText in new[] { "2026-01-01T00:00:00Z", "2026-03-29T00:30:00Z", "2027-02-28T23:59:59Z", "1971-01-01T00:00:00Z", "2989-01-01T00:00:00Z" })
        {
            var from = U(fromText);
            var to = from + CloudMaxSpan(bucket);
            var answer = await rig.Rpc.DispatchAsync("stats.workSeries", new JsonObject
            {
                ["filter"] = new JsonObject(), ["bucket"] = bucket, ["from"] = CloudIso(from), ["to"] = CloudIso(to), ["tz"] = tz,
            }, Ct);
            var n = answer!["buckets"]!.AsArray().Count;
            Assert.InRange(n, 1, WorkSeries.MaxBuckets);
        }
    }

    /// <summary>Zones a browser's Intl gives that the site's shape check lets through: a computer that does not know one is
    /// left out of every chart of a viewer there ("an older Yawble, or not sharing"), so each must be known.</summary>
    [Theory]
    [InlineData("Europe/Kyiv")]
    [InlineData("Europe/Kiev")]
    [InlineData("Asia/Kathmandu")]
    [InlineData("Asia/Katmandu")]
    [InlineData("Asia/Ho_Chi_Minh")]
    [InlineData("Asia/Saigon")]
    [InlineData("Asia/Yangon")]
    [InlineData("America/Nuuk")]
    [InlineData("America/Godthab")]
    [InlineData("America/Argentina/Buenos_Aires")]
    [InlineData("America/Buenos_Aires")]
    [InlineData("America/Indiana/Indianapolis")]
    [InlineData("America/Kentucky/Louisville")]
    [InlineData("America/Havana")]
    [InlineData("America/Santiago")]
    [InlineData("Australia/Lord_Howe")]
    [InlineData("Pacific/Chatham")]
    [InlineData("Pacific/Kiritimati")]
    [InlineData("Etc/UTC")]
    [InlineData("Asia/Shanghai")]
    [InlineData("Asia/Tokyo")]
    [InlineData("Africa/Casablanca")]
    [InlineData("Africa/Johannesburg")]
    [InlineData("America/Sao_Paulo")]
    [InlineData("America/Mexico_City")]
    [InlineData("Europe/Berlin")]
    [InlineData("Europe/Istanbul")]
    [InlineData("Asia/Dubai")]
    public void ABrowsersZone_IsKnownToTheCore(string tz)
    {
        Assert.NotNull(IanaZones.Find(tz));
        Assert.NotNull(IanaZones.WindowsIdOf(tz));
    }

    /// <summary>
    /// The fixed-offset zones Etc/GMT+N and Etc/GMT-N are IANA ids the site lets through (its shape check, and its own
    /// comment names Etc/GMT+5); the core's IANA->Windows table has only Etc/GMT and Etc/UTC, and a core on Windows (no
    /// ICU) makes them with their fixed offset instead (card 1024, IanaZonesEtcTests). Still none in the table.
    /// </summary>
    [Theory]
    [InlineData("Etc/GMT+5")]
    [InlineData("Etc/GMT-14")]
    [InlineData("Etc/GMT+12")]
    public void Finding_EtcGmtOffsetZones_AreNotInTheTable(string tz) => Assert.Null(IanaZones.WindowsIdOf(tz));

    // ------------------------------------------------------------------ DST and boundaries, as properties over whole years

    [Theory]
    [MemberData(nameof(ZonesData))]
    public void EveryDayStart_IsTheFirstLocalTimeOfItsDate_AndDaysAreConsecutive(string tz)
    {
        foreach (var zone in new[] { Zone(tz), IanaZones.FromTable(tz) ?? Zone(tz) })
        {
            var bounds = WorkSeries.Boundaries(U("2026-01-01T12:00:00Z"), U("2027-12-31T12:00:00Z"), WorkSeries.Day, zone);
            for (var i = 0; i < bounds.Count; i++)
            {
                var local = TimeZoneInfo.ConvertTime(bounds[i], zone).DateTime;
                // Midnight, or (where midnight is skipped) the first time that exists: never more than an hour in.
                Assert.True(local.TimeOfDay < TimeSpan.FromHours(1.01), $"{tz}: {WorkSeries.Wire(bounds[i])} is {local:O} local");
                // A minute earlier is the day before.
                Assert.Equal(DateOnly.FromDateTime(local).AddDays(-1), DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(bounds[i].AddMinutes(-1), zone).DateTime));
                if (i > 0)
                {
                    var hours = (bounds[i] - bounds[i - 1]).TotalHours;
                    Assert.InRange(hours, 22.99, 25.01);
                    Assert.Equal(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(bounds[i - 1], zone).DateTime).AddDays(1), DateOnly.FromDateTime(local));
                }
            }
        }
    }

    public static TheoryData<string> ZonesData() => [.. Zones];

    [Theory]
    [MemberData(nameof(ZonesData))]
    public void WeeksMonthsQuartersAndYears_StartWhereTheyShouldInTheZone(string tz)
    {
        var zone = Zone(tz);
        DateTime L(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, zone).DateTime;
        foreach (var b in WorkSeries.Boundaries(U("2026-01-01T12:00:00Z"), U("2027-12-31T12:00:00Z"), WorkSeries.Week, zone))
            Assert.Equal(DayOfWeek.Monday, L(b).DayOfWeek);
        foreach (var b in WorkSeries.Boundaries(U("2026-01-01T12:00:00Z"), U("2027-12-31T12:00:00Z"), WorkSeries.Month, zone))
            Assert.Equal(1, L(b).Day);
        foreach (var b in WorkSeries.Boundaries(U("2026-01-01T12:00:00Z"), U("2029-12-31T12:00:00Z"), WorkSeries.Quarter, zone))
            Assert.Equal((1, 1), (L(b).Day, (L(b).Month - 1) % 3 + 1));
        foreach (var b in WorkSeries.Boundaries(U("2020-01-01T12:00:00Z"), U("2029-12-31T12:00:00Z"), WorkSeries.Year, zone))
            Assert.Equal((1, 1), (L(b).Day, L(b).Month));
    }

    [Fact]
    public void AMidnightThatIsSkipped_StartsTheDayAtTheFirstTimeThatExists()
    {
        // Havana springs forward at 00:00 on 8 March 2026 (to 01:00): the day starts at 01:00 local, 05:00 UTC.
        var havana = Zone("America/Havana");
        var bounds = WorkSeries.Boundaries(U("2026-03-07T12:00:00Z"), U("2026-03-08T12:00:00Z"), WorkSeries.Day, havana);
        Assert.Equal("2026-03-08T05:00:00Z", WorkSeries.Wire(bounds[1]));
        Assert.Equal(23, (bounds[2] - bounds[1]).TotalHours);
    }

    [Fact]
    public void LordHowesHalfHourChange_GivesA23AndAHalfHourDay()
    {
        var zone = Zone("Australia/Lord_Howe");
        var bounds = WorkSeries.Boundaries(U("2026-09-01T00:00:00Z"), U("2026-10-31T00:00:00Z"), WorkSeries.Day, zone);
        var lengths = bounds.Zip(bounds.Skip(1), (a, b) => (b - a).TotalHours).ToList();
        Assert.Contains(23.5, lengths);
        Assert.DoesNotContain(lengths, h => h is not (23.5 or 24));
    }

    // ------------------------------------------------------------------ the sums as properties

    [Fact]
    public void SpansSplitAcrossBoundaries_SumToTheirTimeInsideTheRange_RunningOnesUpToNow()
    {
        var zone = Zone("Europe/London");
        var bounds = WorkSeries.Boundaries(U("2026-03-20T00:00:00Z"), U("2026-04-10T00:00:00Z"), WorkSeries.Day, zone);
        var lo = bounds[0];
        var hi = bounds[^1];
        var now = U("2026-04-02T13:17:00Z");
        var random = new Random(947);
        for (var round = 0; round < 200; round++)
        {
            var spans = new List<SeriesSpan>();
            for (var k = 0; k < 8; k++)
            {
                var start = lo.AddMinutes(random.Next(-3 * 1440, 25 * 1440));
                DateTimeOffset? end = random.Next(4) == 0 ? null : start.AddMinutes(random.Next(0, 5 * 1440));
                spans.Add(new SeriesSpan(start, end));
            }
            var series = WorkSeries.Sum(bounds, [], spans, spans, now);
            long Expected(SeriesSpan s)
            {
                var a = s.Start > lo ? s.Start : lo;
                var e = s.End ?? now;
                var b = e < hi ? e : hi;
                return b > a ? (long)(b - a).TotalMilliseconds : 0;
            }
            Assert.Equal(spans.Sum(Expected), series.Sum(b => b.AgentMs));
            Assert.Equal(series.Select(b => b.AgentMs), series.Select(b => b.ScriptMs));
            // A running one is nothing after now.
            Assert.All(series.Where(b => b.Start >= now), b => Assert.Equal(spans.Where(s => s.End is { } e && e > b.Start && s.Start < b.End).Sum(s =>
            {
                var a = s.Start > b.Start ? s.Start : b.Start;
                var z = s.End!.Value < b.End ? s.End.Value : b.End;
                return z > a ? (long)(z - a).TotalMilliseconds : 0;
            }), b.AgentMs));
        }
    }

    [Fact]
    public void ADeliverable_IsInEachBucketItLivedIn_OnceAndEndedInOnlyOne()
    {
        var bounds = WorkSeries.Boundaries(U("2026-11-01T00:00:00Z"), U("2026-11-30T00:00:00Z"), WorkSeries.Day, TimeZoneInfo.Utc);
        var now = U("2026-11-20T12:00:00Z");
        var random = new Random(944);
        for (var round = 0; round < 300; round++)
        {
            var first = bounds[0].AddMinutes(random.Next(-5 * 1440, 28 * 1440));
            DateTimeOffset? end = random.Next(3) == 0 ? null : first.AddMinutes(random.Next(0, 6 * 1440));
            var how = end is null ? null : random.Next(2) == 0 ? "completed" : "closed";
            var series = WorkSeries.Sum(bounds, [new SeriesDeliverable(1, first, end, how)], [], [], now);
            var last = end ?? (now > first ? now : first); // open and begun after now: where it began
            var lived = Enumerable.Range(0, series.Count).Where(i => first < bounds[i + 1] && last >= bounds[i]).ToList();
            Assert.Equal(lived, Enumerable.Range(0, series.Count).Where(i => series[i].Open + series[i].Completed + series[i].Closed == 1).ToList());
            Assert.All(series, b => Assert.InRange(b.Open + b.Completed + b.Closed, 0, 1));
            var endedIn = series.Count(b => b.Completed + b.Closed == 1);
            Assert.Equal(end is { } e && e >= bounds[0] && e < bounds[^1] ? 1 : 0, endedIn);
        }
    }

    [Fact]
    public void ADeliverableEndingExactlyOnABoundary_EndsInTheNextBucket_AndOneStartingOnIt_IsNotInTheOneBefore()
    {
        var bounds = WorkSeries.Boundaries(U("2026-11-01T00:00:00Z"), U("2026-11-03T00:00:00Z"), WorkSeries.Day, TimeZoneInfo.Utc);
        var s = WorkSeries.Sum(bounds,
        [
            new SeriesDeliverable(1, U("2026-11-01T10:00:00Z"), U("2026-11-02T00:00:00Z"), "completed"),
            new SeriesDeliverable(2, U("2026-11-02T00:00:00Z"), null, null),
        ], [new SeriesSpan(U("2026-11-02T00:00:00Z"), U("2026-11-02T00:00:00Z"))], [], U("2026-11-05T00:00:00Z"));
        Assert.Equal([(1, 0, 0), (1, 1, 0)], s.Select(b => (b.Open, b.Completed, b.Closed)).Take(2));
        Assert.All(s, b => Assert.Equal(0, b.AgentMs));
    }

    // ------------------------------------------------------------------ through the method: runs, Test runs, running items

    [Fact]
    public async Task TestAndSkippedScriptRuns_AreLeftOut_RunningOnesCountUpToNow_AcrossADstNight()
    {
        await using var rig = await Rig.CreateAsync("Alpha:Ada");
        rig.Clock.Now = U("2026-03-28T08:00:00Z");
        var w = rig.Tell("Alpha", "Ada", "Watch the clocks");
        // Ada's run from 23:00 local on the 28th (GMT) to 02:00 BST on the 29th: 1 h before midnight, 1 h after (the clocks skip an hour).
        rig.Run("Alpha", "Ada", w, U("2026-03-28T23:00:00Z"), U("2026-03-29T01:00:00Z"));
        // A run still going since 23:00 BST on the 29th (22:00 UTC); now is 01:00 UTC on the 30th.
        rig.Run("Alpha", "Ada", w, U("2026-03-29T22:00:00Z"), null);
        var tidy = rig.Script("Alpha", "Tidy");
        rig.ScriptRun(tidy, "trigger:1", U("2026-03-28T10:00:00Z"), U("2026-03-28T10:30:00Z"));
        rig.ScriptRun(tidy, "test:concierge", U("2026-03-28T11:00:00Z"), U("2026-03-28T15:00:00Z"), test: true);
        rig.ScriptRun(tidy, "test:concierge", U("2026-03-29T11:00:00Z"), null, test: true); // a running Test run too
        rig.ScriptRun(tidy, "trigger:1", U("2026-03-28T12:00:00Z"), U("2026-03-28T13:00:00Z"), status: "skipped");
        rig.ScriptRun(tidy, "manual", U("2026-03-29T23:30:00Z"), null); // running, 00:30 BST on the 30th
        rig.Clock.Now = U("2026-03-30T01:00:00Z");

        var s = await rig.Series(new { filter = new { }, bucket = "day", from = "2026-03-28", to = "2026-03-30", tz = "Europe/London" });
        Assert.Equal(["2026-03-28T00:00:00Z", "2026-03-29T00:00:00Z", "2026-03-29T23:00:00Z"], s["buckets"]!.AsArray().Select(b => b!["start"]!.GetValue<string>()));
        Assert.Equal([60 * 60_000L, (60 + 60) * 60_000L, 120 * 60_000L], Ms(s, "agentMs"));
        Assert.Equal([30 * 60_000L, 0L, 90 * 60_000L], Ms(s, "scriptMs"));
        Assert.Equal([1, 1, 1], s["buckets"]!.AsArray().Select(b => b!["deliverables"]!["open"]!.GetValue<int>()));
    }

    private static List<long> Ms(JsonObject s, string key) => [.. s["buckets"]!.AsArray().Select(b => b![key]!.GetValue<long>())];

    // ------------------------------------------------------------------ bad inputs: a bad_params error, never a crash

    public static TheoryData<string> Odd() =>
    [
        """{"from":"2026-11-01","to":"2026-11-30","bucket":" day"}""",
        """{"from":"2026-11-01","to":"2026-11-30","bucket":"day "}""",
        """{"from":"2026-11-01","to":"2026-11-30","bucket":"Day"}""",
        """{"from":"2026-11-01","to":"2026-11-30","bucket":"DAY"}""",
        """{"from":"2026-11-01","to":"2026-11-30","bucket":"hour"}""",
        """{"from":"2026-11-01","to":"2026-11-30","bucket":"quarter "}""",
        """{"from":"2026-11-01","to":"2026-11-30","bucket":["day"]}""",
        """{"from":"2026-11-01","to":"2026-11-30","bucket":{"bucket":"day"}}""",
        """{"from":"2026-11-01","to":"2026-11-30","bucket":true}""",
        """{"from":{"at":"2026-11-01"},"to":"2026-11-30"}""",
        """{"from":["2026-11-01"],"to":"2026-11-30"}""",
        """{"from":"2026-11-01","to":true}""",
        """{"from":"2026-11-01T00:00:00+25:00","to":"2026-11-30"}""",
        """{"from":"2026-11-01T00:00:00+14:01","to":"2026-11-30"}""",
        """{"from":"0001-01-01T00:00:00+14:00","to":"2026-11-30"}""",
        """{"from":"2026-11-01","to":"9999-12-31T23:59:59-14:00"}""",
        """{"from":"2026-11-01","to":"2999-12-31","bucket":"day"}""",
        """{"from":"1970-01-01","to":"2999-12-31","bucket":"week"}""",
        """{"from":"1970-01-01","to":"2999-12-31","bucket":"month"}""",
        """{"from":"1970-01-01","to":"2999-12-31","bucket":"quarter"}""",
        """{"from":"1969-12-31","to":"2026-11-30","bucket":"year"}""",
        """{"from":"3000-01-01","to":"3000-01-02","bucket":"year"}""",
        """{"from":"2026-11-30T00:00:00Z","to":"2026-11-30T00:00:00Z"}""",
        """{"from":"2026-11-30","to":"2026-11-29"}""",
        """{"from":"2026-11-30T12:00:00Z","to":"2026-11-30"}""",
        """{"from":"2026-11-01","to":"2026-11-30","tz":"Europe/London\u0000"}""",
        """{"from":"2026-11-01","to":"2026-11-30","tz":"../../../../etc/localtime"}""",
        """{"from":"2026-11-01","to":"2026-11-30","tz":"C:\\Windows\\System32"}""",
        """{"from":"2026-11-01","to":"2026-11-30","tz":"Local"}""",
        """{"from":"2026-11-01","to":"2026-11-30","tz":"UTC+5"}""",
        """{"from":"2026-11-01","to":"2026-11-30","tz":["UTC"]}""",
        """{"from":"2026-11-01","to":"2026-11-30","tz":null}""",
        """{"from":"2026-11-01","to":"2026-11-30","bucket":null}""",
        """{"from":"2026-11-01","to":"2026-11-30","filter":null}""",
        """{"from":"2026-11-01","to":"2026-11-30","filter":{"teamId":-1}}""",
        """{"from":"2026-11-01","to":"2026-11-30","filter":{"teamId":1.5}}""",
        """{"from":"2026-11-01","to":"2026-11-30","filter":{"q":5}}""",
        """{"from":"2026-11-01","to":"2026-11-30","filter":{"q":{"x":1}}}""",
        """{"from":"2026-11-01","to":"2026-11-30","filter":{"state":"Open"}}""",
        """{"from":"2026-11-01","to":"2026-11-30","filter":{"state":" open"}}""",
        """{"from":"2026-11-01","to":"2026-11-30","filter":{"retros":"true"}}""",
        """{"from":"2026-11-01","to":"2026-11-30","filter":{"goal":-5}}""",
        """{"from":"2026-11-01","to":"2026-11-30","filter":{"limit":-1}}""",
        """{"from":"","to":""}""",
        """{"from":"   ","to":"2026-11-30"}""",
        """{}""",
    ];

    [Theory]
    [MemberData(nameof(Odd))]
    public async Task AnOddInput_IsAnAnswerOrABadRequest_NeverACrash(string json)
    {
        await using var rig = await Rig.CreateAsync("Alpha:Ada");
        rig.Tell("Alpha", "Ada", "something");
        try
        {
            var answer = await rig.Rpc.DispatchAsync("stats.workSeries", JsonNode.Parse(json)!.AsObject(), Ct);
            Assert.NotNull(answer!["buckets"]);
        }
        catch (RpcException e)
        {
            Assert.Contains(e.Code, new[] { "bad_params", "no_such_team", "no_such_goal" });
        }
    }

    [Theory]
    [InlineData("""{"from":"2026-11-01","to":"2026-11-30","bucket":" day"}""")]
    [InlineData("""{"from":"2026-11-01","to":"2026-11-30","bucket":"day "}""")]
    [InlineData("""{"from":"2026-11-01","to":"2026-11-30","bucket":"Day"}""")]
    [InlineData("""{"from":"2026-11-01","to":"2026-11-30","bucket":"hour"}""")]
    [InlineData("""{"from":"2026-11-01","to":"2026-11-30","bucket":""}""")]
    [InlineData("""{"from":"2026-11-01","to":"2026-11-30","tz":"Europe/London\u0000"}""")]
    [InlineData("""{"from":"2026-11-01","to":"2026-11-30","tz":"../../../../etc/localtime"}""")]
    [InlineData("""{"from":"2026-11-01","to":"2999-12-31","bucket":"day"}""")]
    [InlineData("""{"from":"2026-11-30","to":"2026-11-29"}""")]
    [InlineData("""{"from":"2026-11-01T00:00:00+25:00","to":"2026-11-30"}""")]
    public async Task TheLookAlikes_AreBadParams(string json)
    {
        await using var rig = await Rig.CreateAsync("Alpha:Ada");
        var e = await Assert.ThrowsAsync<RpcException>(() => rig.Rpc.DispatchAsync("stats.workSeries", JsonNode.Parse(json)!.AsObject(), Ct));
        Assert.Equal("bad_params", e.Code);
    }

    // ------------------------------------------------------------------ the Work statistics group: bypass inputs mean off

    [Theory]
    [InlineData("""{"WorkStats":true}""")]
    [InlineData("""{"workstats":true}""")]
    [InlineData("""{"workStats ":true}""")]
    [InlineData("""{"workStats":"true"}""")]
    [InlineData("""{"workStats":1}""")]
    [InlineData("""{"workStats":"1"}""")]
    [InlineData("""{"workStats":[true]}""")]
    [InlineData("""{"workStats":{"on":true}}""")]
    [InlineData("""{"workStats":null}""")]
    [InlineData("""{}""")]
    public void ABypassInput_LeavesWorkStatisticsOff_ForAFullViewerAndAVisitor(string changes)
    {
        var allows = CloudAllows.None.Apply(JsonNode.Parse(changes)!.AsObject());
        Assert.False(allows.WorkStats);
        Assert.False(allows.ForVisitor().WorkStats);
        var p = new JsonObject { ["filter"] = new JsonObject(), ["from"] = "2026-11-01", ["to"] = "2026-11-30" };
        Assert.Equal(CloudAllows.Refusal(CloudGroup.WorkStats), RemoteAccess.Refusal("stats.workSeries", p, allows, RemoteAccess.Full));
        Assert.Equal(CloudAllows.Refusal(CloudGroup.WorkStats), RemoteAccess.Refusal("stats.workSeries", p, allows, RemoteAccess.Read));
        // Turned on before, the same bypass input does not turn it off either (only false does).
        Assert.True(CloudAllows.None.With(CloudGroup.WorkStats, true).Apply(JsonNode.Parse(changes)!.AsObject()).WorkStats);
        Assert.False(CloudAllows.None.With(CloudGroup.WorkStats, true).Apply(new JsonObject { ["workStats"] = false }).WorkStats);
    }

    [Fact]
    public void OnlyExactlyTrue_TurnsItOn_AndAVisitorSeesOnlyIt()
    {
        var on = CloudAllows.None.Apply(JsonNode.Parse("""{"workStats":true}""")!.AsObject());
        Assert.True(on.WorkStats);
        var visitor = CloudAllows.All.ForVisitor().ToJson();
        Assert.Equal(["workStats"], visitor.Where(kv => kv.Value is JsonValue v && v.GetValue<bool>()).Select(kv => kv.Key));
    }

    [Fact]
    public void SavedLinkSettings_WithoutTheKey_AreOn_AndASavedOffStaysOff()
    {
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var old = JsonSerializer.Deserialize<LinkSettings>("""{"url":"https://example.test","instanceId":"i","secret":"s","allowLogs":true}""", web)!;
        Assert.True(old.AllowWorkStats);
        Assert.True(old.Allows.Has(CloudGroup.WorkStats));
        var off = JsonSerializer.Deserialize<LinkSettings>("""{"url":"https://example.test","instanceId":"i","secret":"s","allowWorkStats":false}""", web)!;
        Assert.False(off.Allows.Has(CloudGroup.WorkStats));
        var saved = JsonSerializer.Deserialize<LinkSettings>(JsonSerializer.Serialize(off, web), web)!;
        Assert.False(saved.Allows.Has(CloudGroup.WorkStats));
    }

    [Theory]
    [InlineData("Stats.workSeries")]
    [InlineData("stats.WorkSeries")]
    [InlineData("stats.workSeries ")]
    [InlineData(" stats.workSeries")]
    [InlineData("stats.workseries")]
    [InlineData("stats.workSeries\u0000")]
    public void ALookAlikeMethod_IsRefusedWhileTheGroupIsOff_AndNeverAVisitorsRead(string method)
    {
        // "stats." is a screen prefix on the allow list, so a look-alike under it falls under the group like the real one
        // (with everything on it reaches the dispatcher, which knows no such method); a Visitor never reads it.
        var off = CloudAllows.All.With(CloudGroup.WorkStats, false);
        Assert.NotNull(RemoteAccess.Refusal(method, new JsonObject(), off, RemoteAccess.Full));
        Assert.NotNull(RemoteAccess.Refusal(method, new JsonObject(), off, RemoteAccess.Read));
        Assert.NotNull(RemoteAccess.Refusal(method, new JsonObject(), CloudAllows.All, RemoteAccess.Read));
        Assert.False(RemoteAccess.Reads(method, new JsonObject()));
    }

    [Theory]
    [InlineData("deliverables.close")]
    [InlineData("deliverables.complete")]
    [InlineData("bus.tell")]
    [InlineData("logs.prunePreview")]
    [InlineData("agents.testSessions")]
    public void WorkStatisticsOn_GivesAVisitorNothingButTheRead(string method) =>
        Assert.NotNull(RemoteAccess.Refusal(method, new JsonObject { ["deliverable"] = 1, ["text"] = "x" }, CloudAllows.All, RemoteAccess.Read));

    // ------------------------------------------------------------------ the rig (fakes only)

    private sealed class Rig : IAsyncDisposable
    {
        public TempDb Db { get; } = new();
        public DeliverableExpiryTests.ManualClock Clock { get; } = new(U("2026-11-18T09:00:00Z"));
        public BusStore Store { get; private set; } = null!;
        public BusEngine Engine { get; private set; } = null!;
        public RpcDispatcher Rpc { get; private set; } = null!;
        public Dictionary<string, long> Teams { get; } = [];

        public static async Task<Rig> CreateAsync(params string[] teams)
        {
            var rig = new Rig();
            rig.Store = new BusStore(rig.Db.ConnectionString, rig.Clock);
            rig.Engine = new BusEngine(rig.Store, new ScriptedRunner(), new BusOptions { IdleOffer = false });
            rig.Engine.Board = new BoardService(new BoardStore(rig.Db.ConnectionString, rig.Clock), rig.Engine);
            foreach (var spec in teams)
            {
                var parts = spec.Split(':');
                rig.Teams[parts[0]] = await rig.Engine.CreateTeamAsync(parts[0], ct: Ct);
                foreach (var member in parts.Skip(1)) await rig.Engine.AddMemberAsync(parts[0], member, ct: Ct);
            }
            var terminals = new TerminalHub(new AppEvents());
            var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
            var dataDir = OperatingSystem.IsWindows() ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data";
            var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
            var ui = new UiRpc(rig.Engine, new PolicyStore(rig.Db.ConnectionString), new MemberLayouts(dataDir, install, home), new FakeModelCredentials(),
                new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, rig.Engine), terminals, 16_384);
            rig.Rpc = new RpcDispatcher(new Yawble.Core.Sandboxing.SandboxPlatformInfo(), () => [], ui: ui);
            return rig;
        }

        public long Tell(string team, string member, string text)
        {
            Clock.Advance(TimeSpan.FromMinutes(1));
            var payload = new JsonObject { ["text"] = text };
            return Store.Append(new NewMessage(MessageTypes.InstructionPrefix + team + "/" + member, payload.ToJsonString(), MessageTypes.PersonSource, null)).Seq;
        }

        private void Sql(string sql, params (string, object?)[] args)
        {
            using var c = new SqliteConnection(Db.ConnectionString);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (k, v) in args) cmd.Parameters.AddWithValue(k, v ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }

        private long Scalar(string sql, params (string, object?)[] args)
        {
            using var c = new SqliteConnection(Db.ConnectionString);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (k, v) in args) cmd.Parameters.AddWithValue(k, v ?? DBNull.Value);
            return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        private static string? T(DateTimeOffset? at) => at?.ToString("O", CultureInfo.InvariantCulture);

        private long MemberId(string team, string name) =>
            Scalar("SELECT m.id FROM members m JOIN teams t ON t.id = m.team_id WHERE t.name = $t AND m.name = $n;", ("$t", team), ("$n", name));

        public void Run(string team, string member, long deliverable, DateTimeOffset start, DateTimeOffset? end)
        {
            Sql("""
                INSERT INTO runs (member_id, queue_id, causation_seq, correlation_id, items, state, queued_at, started_at, ended_at)
                VALUES ($m, 0, $c, $c, 1, $s, $a, $a, $e);
                """, ("$m", MemberId(team, member)), ("$c", deliverable), ("$s", end is null ? "running" : "completed"), ("$a", T(start)), ("$e", T(end)));
            var id = Scalar("SELECT max(id) FROM runs;");
            Sql("""
                INSERT INTO run_records (run_key, bus_run_id, team, member, cli, kind, backend, started_at, ended_at)
                VALUES ($k, $b, $t, $m, 'claude', 'headless', 'fake', $a, $e);
                """, ("$k", "r-" + Guid.NewGuid().ToString("N")), ("$b", id), ("$t", team), ("$m", member), ("$a", T(start)), ("$e", T(end)));
        }

        public long Script(string team, string name)
        {
            var now = T(Clock.Now);
            Sql("INSERT INTO members (team_id, name, role, cli, instructions, created_at, kind) VALUES ($t, $n, 'member', 'claude', '', $a, 'script');",
                ("$t", Teams[team]), ("$n", name), ("$a", now));
            Sql("INSERT INTO scripts (key, name, created_at, updated_at) VALUES ($k, $n, $a, $a);", ("$k", name.ToLowerInvariant()), ("$n", name), ("$a", now));
            Sql("INSERT INTO script_uses (script_id, team_id, member_id, created_at) VALUES ((SELECT max(id) FROM scripts), $t, $m, $a);",
                ("$t", Teams[team]), ("$m", MemberId(team, name)), ("$a", now));
            return Scalar("SELECT max(id) FROM script_uses;");
        }

        public void ScriptRun(long use, string startedBy, DateTimeOffset start, DateTimeOffset? end, bool test = false, string? status = null) =>
            Sql("""
                INSERT INTO script_runs (use_id, started_by, status, test, started_at, ended_at)
                VALUES ($u, $b, $s, $t, $a, $e);
                """, ("$u", use), ("$b", startedBy), ("$s", status ?? (end is null ? "running" : "succeeded")), ("$t", test ? 1 : 0), ("$a", T(start)), ("$e", T(end)));

        public async Task<JsonObject> Series(object args) =>
            (await Rpc.DispatchAsync("stats.workSeries", JsonSerializer.SerializeToNode(args)!.AsObject(), Ct))!.AsObject();

        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync();
            Db.Dispose();
        }
    }
}
