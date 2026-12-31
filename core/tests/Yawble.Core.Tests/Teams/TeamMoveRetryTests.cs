using System.Net;
using System.Text;
using Yawble.Core.Teams;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>A clock a test moves by hand: the waits of a move advance it instead of taking time.</summary>
internal sealed class StepClock : TimeProvider
{
    private long _ticks = TimeSpan.FromHours(1).Ticks;

    public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero) + TimeSpan.FromTicks(_ticks);
    public override long GetTimestamp() => _ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public void Advance(TimeSpan span) => Interlocked.Add(ref _ticks, (long)(span.TotalSeconds * TimeSpan.TicksPerSecond));
}

/// <summary>The one retry rule of the four calls of a move (begin, put part, seal, get part): what is waited for, how long, when it gives up, and what stays final.</summary>
public class TeamMoveRetryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string MoveId = "move0123456789abcdef0123456789ab";
    private const string Bearer = "inst.s3cretvalue";

    private sealed class Rig
    {
        public StepClock Clock { get; } = new();
        public List<TimeSpan> Waits { get; } = [];
        public List<string> Log { get; } = [];
        public List<string> Requests { get; } = [];
        public Func<int, HttpRequestMessage, Task<HttpResponseMessage>> Answer { get; set; } = (_, _) => Task.FromResult(Ok());
        public MoveRetry Retry { get; }
        public HttpTeamMoveCloud Cloud { get; }

        public Rig()
        {
            Retry = new MoveRetry
            {
                Clock = Clock,
                Random = () => 0.5,
                Log = Log.Add,
                Delay = (span, ct) => { ct.ThrowIfCancellationRequested(); Waits.Add(span); Clock.Advance(span); return Task.CompletedTask; },
            };
            Cloud = new HttpTeamMoveCloud(new HttpClient(new Handler(this)), () => (new Uri("https://site.test/"), Bearer), _ => { }, Retry);
        }

        private sealed class Handler(Rig rig) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                rig.Requests.Add(request.Method + " " + request.RequestUri!.AbsolutePath);
                return rig.Answer(rig.Requests.Count, request);
            }
        }
    }

    private static HttpResponseMessage Ok() => new(HttpStatusCode.OK) { Content = new StringContent("{\"missing\":[1]}", Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Status(int code, string? json = null, string? retryAfter = null)
    {
        var r = new HttpResponseMessage((HttpStatusCode)code) { Content = new StringContent(json ?? "<html>bad gateway</html>", Encoding.UTF8, json is null ? "text/html" : "application/json") };
        if (retryAfter is not null) r.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
        return r;
    }

    /// <summary>An answer whose body breaks while it is read: the connection was cut off after the headers.</summary>
    private sealed class CutBody : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) => throw new IOException("connection reset");
        protected override bool TryComputeLength(out long length) { length = -1; return false; }
    }

    /// <summary>The four calls, each answered by the same rule: the name, and the call.</summary>
    private static IEnumerable<(string Name, Func<HttpTeamMoveCloud, CancellationToken, Task> Call)> Calls() =>
    [
        ("begin", (c, ct) => c.BeginTransferAsync(MoveId, 10, 1, ct)),
        ("put", (c, ct) => c.PutPartAsync(MoveId, 1, [1, 2, 3], ct)),
        ("seal", (c, ct) => c.SealAsync(MoveId, ct)),
        ("get", (c, ct) => c.GetPartAsync(MoveId, 1, ct)),
    ];

    [Fact]
    public async Task EachWaitedForStatus_IsRepeated_ForAllFourCalls_ThenSucceeds()
    {
        foreach (var status in new[] { 408, 429, 502, 503, 504 })
            foreach (var (name, call) in Calls())
            {
                var rig = new Rig { Answer = (n, _) => Task.FromResult(n == 1 ? Status(status) : Ok()) };
                await call(rig.Cloud, Ct);
                Assert.True(rig.Requests.Count == 2, $"{name} {status}: {rig.Requests.Count} requests");
                Assert.Single(rig.Waits);
            }
    }

    [Fact]
    public async Task EachKindOfCutOff_IsRepeated_ForAllFourCalls_ThenSucceeds()
    {
        var kinds = new (string Name, Func<HttpRequestMessage, Task<HttpResponseMessage>> Fail)[]
        {
            ("no connection", _ => throw new HttpRequestException("no route")),
            ("cut off", _ => throw new IOException("reset")),
            // The HTTP client's own timeout: a cancel exception, though nobody cancelled.
            ("timeout", _ => throw new TaskCanceledException("timed out", new TimeoutException())),
            ("cut off while the answer is read", _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new CutBody() })),
        };
        foreach (var kind in kinds)
            foreach (var (name, call) in Calls().Where(c => !(c.Name == "put" && kind.Name.Contains("read"))))
            {
                // A part that is stored answers with no body to read, so only the three others can be cut off there.
                var rig = new Rig();
                rig.Answer = (n, r) => n == 1 ? kind.Fail(r) : Task.FromResult(Ok());
                await call(rig.Cloud, Ct);
                Assert.True(rig.Requests.Count == 2, $"{name} / {kind.Name}: {rig.Requests.Count} requests");
            }
    }

    [Fact]
    public async Task EveryOtherRefusal_IsFinal_WithTheSameCodeAndText_AndNotRepeated()
    {
        foreach (var (status, code, text) in new[] { (400, "bad_request", "no"), (401, "unauthorized", "who"), (404, "not_found", "gone"), (410, "gone", "g"), (422, "bad_size", "size"), (500, "server_error", "oops"), (501, "x", "y") })
            foreach (var (name, call) in Calls())
            {
                var rig = new Rig { Answer = (_, _) => Task.FromResult(Status(status, $"{{\"error\":\"{code}\",\"message\":\"{text}\"}}")) };
                var e = await Assert.ThrowsAsync<MoveRefusal>(() => call(rig.Cloud, Ct));
                Assert.Equal((code, text), (e.Code, e.Message));
                Assert.True(rig.Requests.Count == 1, $"{name} {status}");
                Assert.Empty(rig.Waits);
                Assert.Empty(rig.Log);
            }

        var big = new Rig { Answer = (_, _) => Task.FromResult(Status(413, "{\"error\":\"too_large\",\"message\":\"25 GiB\"}")) };
        Assert.Equal("too_large", (await Assert.ThrowsAsync<MoveRefusal>(() => big.Cloud.BeginTransferAsync(MoveId, 1, 1, Ct))).Code);
        var sealedAlready = new Rig { Answer = (_, _) => Task.FromResult(Status(409, "{\"error\":\"sealed\",\"message\":\"done\"}")) };
        Assert.Equal("sealed", (await Assert.ThrowsAsync<MoveRefusal>(() => sealedAlready.Cloud.PutPartAsync(MoveId, 1, [1], Ct))).Code);
        // A repeat of a seal after the first answer was lost: the site answers incomplete with the list, as it did the first time.
        var incomplete = new Rig { Answer = (_, _) => Task.FromResult(Status(409, "{\"error\":\"incomplete\",\"missing\":[2]}")) };
        Assert.Equal([2], await incomplete.Cloud.SealAsync(MoveId, Ct));
        Assert.Single(incomplete.Requests);
    }

    [Fact]
    public async Task RetryAfter_InSecondsOrAsADate_IsTheWait_AtMostAMinute()
    {
        var rig = new Rig { Answer = (n, _) => Task.FromResult(n == 1 ? Status(503, "{\"error\":\"busy\",\"message\":\"busy\"}", "7") : Ok()) };
        await rig.Cloud.SealAsync(MoveId, Ct);
        Assert.Equal([TimeSpan.FromSeconds(7)], rig.Waits);

        var big = new Rig { Answer = (n, _) => Task.FromResult(n == 1 ? Status(503, null, "3600") : Ok()) };
        await big.Cloud.SealAsync(MoveId, Ct);
        Assert.Equal([MoveRetry.LongestRetryAfter], big.Waits);

        var date = new Rig();
        var when = date.Clock.GetUtcNow().AddSeconds(12).ToString("R");
        date.Answer = (n, _) => Task.FromResult(n == 1 ? Status(429, null, when) : Ok());
        await date.Cloud.SealAsync(MoveId, Ct);
        Assert.InRange(date.Waits.Single().TotalSeconds, 10, 12);

        var past = new Rig();
        past.Answer = (n, _) => Task.FromResult(n == 1 ? Status(503, null, past.Clock.GetUtcNow().AddMinutes(-5).ToString("R")) : Ok());
        await past.Cloud.SealAsync(MoveId, Ct);
        Assert.Equal([TimeSpan.Zero], past.Waits);

        // Not readable: the ordinary pause.
        var junk = new Rig { Answer = (n, _) => Task.FromResult(n == 1 ? Status(503, null, "soon") : Ok()) };
        await junk.Cloud.SealAsync(MoveId, Ct);
        Assert.InRange(junk.Waits.Single().TotalSeconds, 0.75, 1);
    }

    [Fact]
    public async Task ThePauses_GrowFromAboutASecondToThirtySeconds_WithRandomness()
    {
        var rig = new Rig { Answer = (n, _) => Task.FromResult(n <= 12 ? Status(503) : Ok()) };
        await rig.Cloud.SealAsync(MoveId, Ct);
        Assert.Equal(12, rig.Waits.Count);
        Assert.InRange(rig.Waits[0].TotalSeconds, 0.75, 1);
        Assert.True(rig.Waits[1] > rig.Waits[0] && rig.Waits[2] > rig.Waits[1]);
        Assert.All(rig.Waits, w => Assert.InRange(w.TotalSeconds, 0.75, 30));
        Assert.InRange(rig.Waits[^1].TotalSeconds, 22, 30);

        // The same pause with the dice at both ends differs.
        var low = new MoveRetry { Random = () => 0 }.Pause(3);
        var high = new MoveRetry { Random = () => 1 }.Pause(3);
        Assert.True(low < high);
        Assert.Equal(TimeSpan.FromSeconds(4), high);
    }

    [Fact]
    public async Task GivesUp_AfterThirtyMinutesWithoutASuccess_WithAPlainSentence()
    {
        var rig = new Rig { Answer = (_, _) => Task.FromResult(Status(503, "{\"error\":\"busy\",\"message\":\"x\"}", "30")) };
        var e = await Assert.ThrowsAsync<MoveRefusal>(() => rig.Cloud.PutPartAsync(MoveId, 1, [1], Ct));
        Assert.Equal(MoveRetry.GaveUpCode, e.Code);
        Assert.Contains("too busy", e.Message);
        Assert.DoesNotContain("503", e.Message);
        var waited = rig.Waits.Aggregate(TimeSpan.Zero, (a, b) => a + b);
        Assert.InRange(waited.TotalMinutes, 30, 31);

        var down = new Rig { Answer = (_, _) => throw new HttpRequestException("no route") };
        var gone = await Assert.ThrowsAsync<MoveRefusal>(() => down.Cloud.BeginTransferAsync(MoveId, 1, 1, Ct));
        Assert.Equal(MoveRetry.GaveUpCode, gone.Code);
        Assert.Contains("could not be reached", gone.Message);
    }

    [Fact]
    public async Task EachSuccess_StartsTheThirtyMinutesAgain()
    {
        // Twenty minutes of waiting, a success, twenty more: no call gave up, though the move waited 40 minutes in all.
        var rig = new Rig();
        long failUntil = 0;
        rig.Answer = (_, _) => Task.FromResult(rig.Clock.GetTimestamp() < failUntil ? Status(503, null, "20") : Ok());
        for (var round = 0; round < 2; round++)
        {
            failUntil = (rig.Clock.GetTimestamp() + TimeSpan.TicksPerMinute * 20);
            await rig.Cloud.SealAsync(MoveId, Ct);
        }
        Assert.InRange(rig.Waits.Aggregate(TimeSpan.Zero, (a, b) => a + b).TotalMinutes, 39, 41);
    }

    [Fact]
    public async Task AComputerThatSleepsDuringAnAttempt_DoesNotUseTheThirtyMinutesUp()
    {
        // The clock jumps 2 hours inside the attempt (the computer slept), the connection is cut, and the next attempt succeeds.
        var rig = new Rig();
        rig.Answer = (n, _) =>
        {
            if (n != 1) return Task.FromResult(Ok());
            rig.Clock.Advance(TimeSpan.FromHours(2));
            throw new IOException("reset");
        };
        await rig.Cloud.SealAsync(MoveId, Ct);
        Assert.Equal(2, rig.Requests.Count);
    }

    [Fact]
    public async Task AComputerThatSleepsDuringAPause_DoesNotUseTheThirtyMinutesUp()
    {
        var rig = new Rig { Answer = (n, _) => Task.FromResult(n <= 2 ? Status(503) : Ok()) };
        var delay = rig.Retry.Delay;
        rig.Retry.Delay = async (span, ct) => { await delay(span, ct); if (rig.Requests.Count == 1) rig.Clock.Advance(TimeSpan.FromHours(2)); };
        await rig.Cloud.SealAsync(MoveId, Ct);
        Assert.Equal(3, rig.Requests.Count);
    }

    [Fact]
    public async Task EveryRoundCountsAtMostThreeMinutes_SoRealFailuresStillGiveUp()
    {
        // Each attempt takes 10 minutes of clock (a sleep or a very slow site): rounds count 3 minutes each, so it gives up after 10 rounds, not 3.
        var rig = new Rig { Answer = (_, _) => { return Task.FromException<HttpResponseMessage>(new IOException("reset")); } };
        var inner = rig.Answer;
        rig.Answer = (n, r) => { rig.Clock.Advance(TimeSpan.FromMinutes(10)); return inner(n, r); };
        await Assert.ThrowsAsync<MoveRefusal>(() => rig.Cloud.SealAsync(MoveId, Ct));
        Assert.Equal(10, rig.Requests.Count);
    }

    [Fact]
    public async Task ACancelDuringAWait_EndsItAtOnce_AndATimeoutIsNotACancel()
    {
        using var cts = new CancellationTokenSource();
        var rig = new Rig { Answer = (_, _) => Task.FromResult(Status(503)) };
        var waiting = new TaskCompletionSource();
        rig.Retry.Delay = async (_, ct) => { waiting.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); };
        var task = rig.Cloud.PutPartAsync(MoveId, 1, [1], cts.Token);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.False(task.IsCompleted);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        Assert.Single(rig.Requests);

        // A cancel that comes while the call is on the wire is a cancel, not a timeout to repeat.
        using var cts2 = new CancellationTokenSource();
        var wire = new Rig();
        wire.Answer = async (_, _) => { await cts2.CancelAsync(); throw new TaskCanceledException("cancelled", null, cts2.Token); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wire.Cloud.GetPartAsync(MoveId, 1, cts2.Token));
        Assert.Single(wire.Requests);
        Assert.Empty(wire.Waits);
    }

    [Fact]
    public async Task OneLineWhenAWaitStarts_OneWhenItEnds_AndNeverASecretOrAnAddress()
    {
        var rig = new Rig { Answer = (n, _) => Task.FromResult(n <= 4 ? Status(503, null, "5") : Ok()) };
        await rig.Cloud.PutPartAsync(MoveId, 3, [1], Ct);
        Assert.Equal(2, rig.Log.Count);
        Assert.Contains("part 3", rig.Log[0]);
        Assert.Contains("busy", rig.Log[0]);
        Assert.Contains("over", rig.Log[1]);
        Assert.All(rig.Log, l => Assert.DoesNotContain(Bearer, l));
        Assert.All(rig.Log, l => Assert.DoesNotContain("site.test", l));
        Assert.All(rig.Log, l => Assert.DoesNotContain("s3cretvalue", l));

        var quiet = new Rig();
        await quiet.Cloud.SealAsync(MoveId, Ct);
        Assert.Empty(quiet.Log);

        var gaveUp = new Rig { Answer = (_, _) => throw new HttpRequestException("https://site.test/api inst.s3cretvalue") };
        await Assert.ThrowsAsync<MoveRefusal>(() => gaveUp.Cloud.SealAsync(MoveId, Ct));
        Assert.Equal(2, gaveUp.Log.Count);
        Assert.Contains("gave up", gaveUp.Log[1]);
        Assert.All(gaveUp.Log, l => Assert.DoesNotContain("s3cretvalue", l));
        Assert.All(gaveUp.Log, l => Assert.DoesNotContain("site.test", l));
    }

    [Fact]
    public async Task ARepeatedPart_AndARepeatedSeal_AreAnsweredLikeTheFirstTime()
    {
        // The site stores a part sent again over the first, and a seal sent again answers done: the first answer was lost, the repeat is safe.
        var rig = new Rig { Answer = (n, _) => n == 1 ? throw new IOException("answer lost") : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)) };
        await rig.Cloud.PutPartAsync(MoveId, 2, [9], Ct);
        Assert.Equal(["PUT /api/link/moves/" + MoveId + "/parts/2", "PUT /api/link/moves/" + MoveId + "/parts/2"], rig.Requests);
        var seal = new Rig { Answer = (n, _) => n == 1 ? throw new IOException("answer lost") : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)) };
        Assert.Empty(await seal.Cloud.SealAsync(MoveId, Ct));
    }
}
