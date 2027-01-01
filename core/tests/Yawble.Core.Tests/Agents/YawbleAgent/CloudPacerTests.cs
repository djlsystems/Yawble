using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Yawble.Core.Credentials;
using Yawble.Core.Gateway;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Gateway;
using Xunit;

namespace Yawble.Core.Tests.Agents.YawbleAgent;

/// <summary>The computer's one Yawble Cloud token bucket: calls queue instead of failing, the cloud's headers feed it, and runs share it fairly.</summary>
public sealed class CloudPacerTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A clock a test moves; its timers fire when it passes them.</summary>
    private sealed class ManualTime : TimeProvider
    {
        private readonly object _gate = new();
        private DateTimeOffset _now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
        private readonly List<(DateTimeOffset Due, Action Fire, bool[] Off)> _timers = [];

        public override DateTimeOffset GetUtcNow() { lock (_gate) return _now; }
        public override long GetTimestamp() { lock (_gate) return _now.UtcTicks; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var off = new bool[1];
            lock (_gate) _timers.Add((_now + dueTime, () => callback(state), off));
            return new Handle(off);
        }

        public void Advance(TimeSpan by)
        {
            List<Action> due;
            lock (_gate)
            {
                _now += by;
                due = _timers.Where(t => t.Due <= _now && !t.Off[0]).Select(t => t.Fire).ToList();
                _timers.RemoveAll(t => t.Due <= _now);
            }
            foreach (var fire in due) fire();
        }

        private sealed class Handle(bool[] off) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => false;
            public void Dispose() => off[0] = true;
            public ValueTask DisposeAsync() { off[0] = true; return ValueTask.CompletedTask; }
        }
    }

    private readonly ManualTime _time = new();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task ACallWithinTheLimitGoesAtOnce_AndTheOneAfterItWaitsForTheWindow()
    {
        using var pacer = new CloudPacer(_time, startingLimit: 2);
        await pacer.WaitAsync("a", Ct);
        await pacer.WaitAsync("a", Ct);
        var third = pacer.WaitAsync("a", Ct);
        Assert.False(third.IsCompleted);
        var state = pacer.State;
        Assert.Equal((1, 1), (state.WaitingCalls, state.WaitingRuns));
        Assert.Equal(_time.GetUtcNow() + CloudPacer.DefaultWindow, state.ResumesAt);

        _time.Advance(TimeSpan.FromSeconds(59));
        Assert.False(third.IsCompleted);
        _time.Advance(TimeSpan.FromSeconds(1));
        await third.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Null(pacer.State.ResumesAt);
    }

    [Fact]
    public async Task SeveralRunsShareTheBucketFairly_AndNoCallFails()
    {
        using var pacer = new CloudPacer(_time, startingLimit: 4);
        // The first window is spent by run a alone; then a, b and c each queue four calls.
        for (var i = 0; i < 4; i++) await pacer.WaitAsync("a", Ct);
        var order = new ConcurrentQueue<string>();
        var all = new List<Task>();
        foreach (var run in new[] { "a", "b", "c" })
            for (var i = 0; i < 4; i++)
            {
                var r = run;
                all.Add(pacer.WaitAsync(r, Ct).ContinueWith(_ => order.Enqueue(r), TaskScheduler.Default));
            }
        Assert.Equal(12, pacer.State.WaitingCalls);

        _time.Advance(CloudPacer.DefaultWindow);
        await Wait.UntilAsync(() => order.Count == 4, "the first four tokens");
        var firstWindow = order.ToArray();
        // 4 tokens among 3 waiting runs: every run is served before any run gets a second.
        Assert.Contains("a", firstWindow);
        Assert.Contains("b", firstWindow);
        Assert.Contains("c", firstWindow);
        for (var window = 0; window < 2; window++) _time.Advance(CloudPacer.DefaultWindow);
        await Task.WhenAll(all).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(12, order.Count);
        Assert.Equal(4, order.Count(r => r == "a"));
        Assert.Equal(4, order.Count(r => r == "b"));
        Assert.Equal(4, order.Count(r => r == "c"));
    }

    [Fact]
    public async Task TheCloudsHeadersSetTheLimit_AndA429MakesEveryCallWaitForRetryAfter()
    {
        using var pacer = new CloudPacer(_time, startingLimit: 2);
        pacer.Observe(200, limit: 10, remaining: 9, resetSeconds: 30, retryAfterSeconds: null);
        for (var i = 0; i < 9; i++) await pacer.WaitAsync("a", Ct);
        var tenth = pacer.WaitAsync("b", Ct);
        Assert.False(tenth.IsCompleted); // the nine left are spent, then the window's 30 s end
        _time.Advance(TimeSpan.FromSeconds(30));
        await tenth.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        pacer.Observe(429, limit: 10, remaining: 0, resetSeconds: 20, retryAfterSeconds: 7);
        var held = pacer.WaitAsync("a", Ct);
        Assert.False(held.IsCompleted);
        Assert.Equal(_time.GetUtcNow().AddSeconds(20), pacer.State.ResumesAt); // the later of Retry-After and the window
        _time.Advance(TimeSpan.FromSeconds(19));
        Assert.False(held.IsCompleted);
        _time.Advance(TimeSpan.FromSeconds(1));
        await held.WaitAsync(TimeSpan.FromSeconds(5), Ct);
    }

    [Fact]
    public async Task ACancelledWaitLeavesTheQueue_AndAFinishedRunGivesItsShareUp()
    {
        using var pacer = new CloudPacer(_time, startingLimit: 1);
        await pacer.WaitAsync("a", Ct);
        using var cts = new CancellationTokenSource();
        var waiting = pacer.WaitAsync("b", cts.Token);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(0, pacer.State.WaitingCalls);
        Assert.Equal(2, pacer.ActiveRuns);
        pacer.Forget("b");
        Assert.Equal(1, pacer.ActiveRuns);
    }

    /// <summary>A fake cloud: the first call is rate-limited (naming the limit it hit), later ones are answered.</summary>
    private sealed class LimitedCloud : HttpMessageHandler
    {
        public ConcurrentQueue<string?> Runs { get; } = new();
        private int _calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Runs.Enqueue(request.Headers.TryGetValues(CloudPacer.RunsHeader, out var v) ? string.Join(",", v) : null);
            if (Interlocked.Increment(ref _calls) == 1)
            {
                var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("""{"error":"rate_limited","message":"slow down"}""", Encoding.UTF8, "application/json"),
                };
                limited.Headers.TryAddWithoutValidation("Retry-After", "1");
                limited.Headers.TryAddWithoutValidation(CloudPacer.ScopeHeader, "computer");
                limited.Headers.TryAddWithoutValidation(CloudPacer.RemainingHeader, "0");
                return Task.FromResult(limited);
            }
            var ok = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("data: [DONE]\n\n", Encoding.UTF8, "text/event-stream") };
            ok.Headers.TryAddWithoutValidation(CloudPacer.ScopeHeader, "computer");
            ok.Headers.TryAddWithoutValidation(CloudPacer.LimitHeader, "120");
            ok.Headers.TryAddWithoutValidation(CloudPacer.RemainingHeader, "119");
            return Task.FromResult(ok);
        }
    }

    [Fact]
    public async Task AThroughTheGateway_ACloud429ThatNamesItsLimitIsWaitedOutAndTheCliSeesAnAnswer()
    {
        using var db = new TempDb();
        var credentials = CredentialService.FileFallback(Path.Combine(db.Dir, "data"), db.ConnectionString);
        var model = new YawbleAgentModel(credentials);
        var link = YawbleCloudLink.From("https://cloud.example.com/yawble/", "inst-42", null)!;
        model.CloudLink = () => link;
        YawbleAgentModelTests.GiveAccess(model, link, "yat_FAKE-agent-token-for-tests-0000");
        var cloud = new LimitedCloud();
        using var host = new GatewayHost(new GatewayCredentials(credentials, GrokHome.InDataDir(Path.Combine(db.Dir, "data")), null, yawbleAgent: model),
            new GatewayLog(db.ConnectionString), new RunTokenRegistry(), new GatewayHostOptions
            {
                Listener = () => new InMemoryGatewayListener(),
                UpstreamHandler = cloud,
                ConnectDialer = new FakeConnectDialer(),
            });
        await using var gateway = host.Start(new RunGatewaySpec(7, "Alpha/agent1", RunGatewaySpec.VhostsFor("yawble-agent", default), [], TimeSpan.FromHours(1))
            { RunKey = "run-7" }, new NoBus());
        using var client = ProxyClient.For(gateway);
        var request = new HttpRequestMessage(HttpMethod.Post, "http://" + Vhosts.YawbleAgent + "/chat/completions")
        {
            Content = new StringContent("""{"model":"m","messages":[]}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("api-key", gateway.Token.Value);
        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, cloud.Runs.Count); // limited once, then sent again: no failure for the CLI
        Assert.All(cloud.Runs, runs => Assert.Equal("1", runs)); // the cloud is told how many runs this computer has
    }
}
