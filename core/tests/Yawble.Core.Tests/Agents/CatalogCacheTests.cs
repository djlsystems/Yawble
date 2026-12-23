using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Xunit;
using Yawble.Core.Agents;

namespace Yawble.Core.Tests.Agents;

public sealed class CatalogCacheTests : IDisposable
{
    private readonly string _dir = Path.Combine(TestTemp.Root, "cat-" + Guid.NewGuid().ToString("N")[..8]);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private static string Json(long version = 1, string extra = "", string model = "m-1", string price = """{"input":1,"cachedInput":0.1,"output":4}""") =>
        $$"""{"schema":1,"version":{{version}},"generatedAt":"2026-12-15T04:00:00Z","agents":[{"id":"claude","name":"Claude Code","billing":"subscription"}],"models":[{"agent":"claude","id":"{{model}}","name":"M","maker":"Anthropic","tier":"premium","state":"active","price":{{price}},"blended":3.25,"description":"d"{{extra}}}]}""";

    private static byte[] B(string s) => Encoding.UTF8.GetBytes(s);

    private sealed class Fake(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(answer(request));
        }
    }

    private static HttpResponseMessage Ok(string body, string? etag = "\"cat-1-aa\"")
    {
        var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (etag is not null) r.Headers.ETag = EntityTagHeaderValue.Parse(etag);
        return r;
    }

    private (CatalogRefresher Refresher, CatalogStore Store, Fake Http, FakeTime Clock) Make(Func<HttpRequestMessage, HttpResponseMessage> answer, Func<double>? jitter = null)
    {
        var store = new CatalogStore(_dir);
        var http = new Fake(answer);
        var clock = new FakeTime();
        return (new CatalogRefresher(store, new CatalogClient("https://example.test/api/catalog/models", http), clock, jitter ?? (() => 0.5)), store, http, clock);
    }

    /// <summary>A clock whose timers fire only when the test advances it.</summary>
    private sealed class FakeTime : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<ManualTimer> _timers = [];
        public DateTimeOffset Now { get; set; } = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var t = new ManualTimer(this, callback, state);
            t.Change(dueTime, period);
            lock (_gate) _timers.Add(t);
            return t;
        }

        public void Advance(TimeSpan by)
        {
            Now += by;
            ManualTimer[] due;
            lock (_gate) due = _timers.Where(t => t.Due is { } d && d <= Now).ToArray();
            foreach (var t in due) t.Fire();
        }

        private sealed class ManualTimer(FakeTime owner, TimerCallback callback, object? state) : ITimer
        {
            public DateTimeOffset? Due { get; private set; }
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Due = dueTime == Timeout.InfiniteTimeSpan ? null : owner.Now + dueTime;
                return true;
            }
            public void Fire() { Due = null; callback(state); }
            public void Dispose() { Due = null; lock (owner._gate) owner._timers.Remove(this); }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
    // --- the reader -----------------------------------------------------------------------------------------

    [Fact]
    public void TheReader_TakesTheShape_AndIgnoresUnknownFields()
    {
        var doc = CatalogJson.Parse(B(Json(7, ",\"future\":1")), out var error);
        Assert.Null(error);
        Assert.Equal(7, doc!.Version);
        var m = Assert.Single(doc.Models);
        Assert.Equal(("claude", "m-1", "premium"), (m.Agent, m.Id, m.Tier));
        Assert.Equal(new CatalogPrice(1, 0.1, 4), m.Price);
        Assert.Equal(3.25, m.Blended);
    }

    [Theory]
    [InlineData("""{"schema":2,"models":[]}""")]
    [InlineData("""{"models":[]}""")]
    [InlineData("""[]""")]
    [InlineData("not json")]
    [InlineData("""{"schema":1,"models":[{"agent":"claude","id":"bad id"}]}""")]
    [InlineData("""{"schema":1,"models":[{"agent":"claude","id":"a","state":"gone"}]}""")]
    [InlineData("""{"schema":1,"models":[{"agent":"claude","id":"a","tier":"gold"}]}""")]
    [InlineData("""{"schema":1,"models":[{"agent":"claude","id":"a","price":{"input":-1,"output":1}}]}""")]
    [InlineData("""{"schema":1,"models":[{"agent":"claude","id":"a","price":{"input":1}}]}""")]
    [InlineData("""{"schema":1,"models":[{"agent":"claude","id":"a"},{"agent":"claude","id":"a"}]}""")]
    public void TheReader_RejectsWhatFailsACheck(string body) => Assert.Null(CatalogJson.Parse(B(body), out _));

    [Fact]
    public void TheReader_RejectsTooManyModels_AndAnOversizedBody()
    {
        var many = string.Join(",", Enumerable.Range(0, CatalogJson.MaxModels + 1).Select(i => $$"""{"agent":"claude","id":"m{{i}}"}"""));
        Assert.Null(CatalogJson.Parse(B($$"""{"schema":1,"models":[{{many}}]}"""), out _));
        Assert.Null(CatalogJson.Parse(new byte[CatalogJson.MaxBytes + 1], out _));
    }

    [Fact]
    public void TheReader_CapsLongStrings()
    {
        var doc = CatalogJson.Parse(B(Json(extra: "").Replace("\"description\":\"d\"", $"\"description\":\"{new string('x', 5000)}\"")), out _);
        Assert.Equal(1000, doc!.Models[0].Description.Length);
    }

    // --- the client -----------------------------------------------------------------------------------------

    [Fact]
    public async Task TheClient_SendsNoCredential_AndTheEtag()
    {
        var http = new Fake(_ => Ok(Json()));
        var client = new CatalogClient("https://example.test/c", http);
        var r = await client.FetchAsync("\"cat-0-zz\"", CancellationToken.None);
        Assert.Equal(CatalogFetchKind.Updated, r.Kind);
        Assert.Equal("\"cat-1-aa\"", r.ETag);
        var request = Assert.Single(http.Requests);
        Assert.Equal("\"cat-0-zz\"", request.Headers.GetValues("If-None-Match").Single());
        Assert.Null(request.Headers.Authorization);
        Assert.False(request.Headers.Contains("Cookie"));
        Assert.Equal(new[] { "Accept", "If-None-Match" }, request.Headers.Select(h => h.Key).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task TheClient_304_IsNotModified()
    {
        var client = new CatalogClient("https://example.test/c", new Fake(_ => new HttpResponseMessage(HttpStatusCode.NotModified)));
        Assert.Equal(CatalogFetchKind.NotModified, (await client.FetchAsync("\"x\"", CancellationToken.None)).Kind);
    }

    [Theory]
    [InlineData(500, true)]
    [InlineData(503, true)]
    [InlineData(429, true)]
    [InlineData(404, false)]
    [InlineData(403, false)]
    public async Task TheClient_FailureStatus_SaysWhetherToRetry(int status, bool retry)
    {
        var client = new CatalogClient("https://example.test/c", new Fake(_ => new HttpResponseMessage((HttpStatusCode)status)));
        var r = await client.FetchAsync(null, CancellationToken.None);
        Assert.Equal((CatalogFetchKind.Failed, retry), (r.Kind, r.Retry));
    }

    [Fact]
    public async Task TheClient_AnInvalidPayload_IsRejectedWhole_WithoutRetry()
    {
        var logs = new List<string>();
        var client = new CatalogClient("https://example.test/c", new Fake(_ => Ok("""{"schema":1,"models":[{"agent":"a","id":"b c"}]}""")), log: logs.Add);
        var r = await client.FetchAsync(null, CancellationToken.None);
        Assert.Equal((CatalogFetchKind.Failed, false), (r.Kind, r.Retry));
        Assert.Null(r.Document);
        Assert.DoesNotContain(logs, l => l.Contains(Environment.MachineName, StringComparison.OrdinalIgnoreCase) || l.Contains("https://"));
    }

    [Fact]
    public async Task TheClient_AnOversizedBody_IsRejected()
    {
        var client = new CatalogClient("https://example.test/c", new Fake(_ => Ok(new string(' ', CatalogJson.MaxBytes + 10))));
        Assert.Equal(CatalogFetchKind.Failed, (await client.FetchAsync(null, CancellationToken.None)).Kind);
    }

    [Fact]
    public async Task TheClient_ANetworkError_KeepsAndRetries()
    {
        var client = new CatalogClient("https://example.test/c", new Fake(_ => throw new HttpRequestException("no route")));
        var r = await client.FetchAsync(null, CancellationToken.None);
        Assert.Equal((CatalogFetchKind.Failed, true), (r.Kind, r.Retry));
    }

    [Fact]
    public async Task TheClient_ATimeout_IsAFailureToRetry()
    {
        var client = new CatalogClient("https://example.test/c", new Hang(), TimeSpan.FromMilliseconds(50));
        var r = await client.FetchAsync(null, CancellationToken.None);
        Assert.Equal((CatalogFetchKind.Failed, true), (r.Kind, r.Retry));
    }

    /// <summary>An in-memory "network": each connection is answered with a raw HTTP response and counted per port. No socket is opened.</summary>
    private sealed class MemoryNet
    {
        private readonly Dictionary<int, Func<string>> _servers = [];
        private readonly Dictionary<int, int> _hits = [];
        public int Hits(int port) { lock (_hits) return _hits.GetValueOrDefault(port); }
        public void Serve(int port, Func<string> response) => _servers[port] = response;

        public SocketsHttpHandler Handler()
        {
            var handler = CatalogClient.ProductionHandler();
            handler.UseProxy = false;
            handler.ConnectCallback = (context, ct) =>
            {
                var port = context.DnsEndPoint.Port;
                lock (_hits) _hits[port] = _hits.GetValueOrDefault(port) + 1;
                var toServer = new System.IO.Pipelines.Pipe();
                var toClient = new System.IO.Pipelines.Pipe();
                _ = Task.Run(async () =>
                {
                    var input = toServer.Reader.AsStream();
                    var buffer = new byte[4096];
                    var read = new StringBuilder();
                    while (!read.ToString().Contains("\r\n\r\n"))
                    {
                        var n = await input.ReadAsync(buffer);
                        if (n == 0) return;
                        read.Append(Encoding.ASCII.GetString(buffer, 0, n));
                    }
                    var bytes = Encoding.UTF8.GetBytes(_servers[port]());
                    await toClient.Writer.WriteAsync(bytes);
                    await toClient.Writer.CompleteAsync();
                });
                return ValueTask.FromResult<Stream>(new Duplex(toClient.Reader.AsStream(), toServer.Writer.AsStream()));
            };
            return handler;
        }

        private sealed class Duplex(Stream read, Stream write) : Stream
        {
            public override bool CanRead => true;
            public override bool CanWrite => true;
            public override bool CanSeek => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() => write.Flush();
            public override int Read(byte[] buffer, int offset, int count) => read.Read(buffer, offset, count);
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => read.ReadAsync(buffer, ct);
            public override void Write(byte[] buffer, int offset, int count) => write.Write(buffer, offset, count);
            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => write.WriteAsync(buffer, ct);
            public override Task FlushAsync(CancellationToken ct) => write.FlushAsync(ct);
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
        }
    }

    [Fact]
    public async Task TheClient_ARedirect_IsNotFollowed_AndSavesNothing()
    {
        var body = Json();
        var net = new MemoryNet();
        net.Serve(81, () => "HTTP/1.1 302 Found\r\nLocation: http://other.test:82/c\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        net.Serve(82, () => $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}");
        var store = new CatalogStore(_dir);
        var handler = net.Handler();
        Assert.False(handler.AllowAutoRedirect);
        var refresher = new CatalogRefresher(store, new CatalogClient("http://first.test:81/c", handler), new FakeTime(), () => 0.5);
        var r = await refresher.RefreshAsync(CancellationToken.None);
        Assert.Equal(CatalogFetchKind.Failed, r.Kind);
        Assert.Equal("status 302", r.Error);
        Assert.Equal(1, net.Hits(81));
        Assert.Equal(0, net.Hits(82));
        Assert.Null(store.Load());
    }


    private sealed class Hang : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage();
        }
    }

    // --- the store ------------------------------------------------------------------------------------------

    [Fact]
    public void TheStore_SaveThenLoad_RoundTrips_AndLeavesNoTempFile()
    {
        var store = new CatalogStore(_dir);
        Assert.Null(store.Load());
        var body = B(Json(4));
        var at = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        store.Save(body, CatalogJson.Parse(body, out _)!, "\"e\"", at);
        var loaded = store.Load()!;
        Assert.Equal((4L, "\"e\"", at, false), (loaded.Document.Version, loaded.Meta!.ETag, loaded.Meta.FetchedAt, loaded.FromSnapshot));
        Assert.DoesNotContain(Directory.GetFiles(_dir), f => f.EndsWith(".tmp"));
    }

    [Fact]
    public void TheStore_ACorruptOrChangedFile_IsIgnored_NotDeleted()
    {
        var store = new CatalogStore(_dir);
        var body = B(Json());
        store.Save(body, CatalogJson.Parse(body, out _)!, null, DateTimeOffset.UtcNow);
        File.WriteAllText(Path.Combine(_dir, "catalog.json"), "{ broken");
        Assert.Null(store.Load());
        Assert.True(File.Exists(Path.Combine(_dir, "catalog.json")));
        File.WriteAllBytes(Path.Combine(_dir, "catalog.json"), B(Json(9))); // valid, but not the one the meta describes
        Assert.Null(store.Load());
        File.WriteAllBytes(Path.Combine(_dir, "catalog.json"), new byte[CatalogJson.MaxBytes + 1]);
        Assert.Null(store.Load());
    }

    [Fact]
    public void TheStore_Stale_AfterSevenDays()
    {
        var now = new DateTimeOffset(2026, 12, 15, 0, 0, 0, TimeSpan.Zero);
        var store = new CatalogStore(_dir);
        var body = B(Json());
        store.Save(body, CatalogJson.Parse(body, out _)!, null, now.AddDays(-7).AddMinutes(-1));
        Assert.True(store.Load()!.IsStale(now));
        store.Touch(now.AddDays(-6));
        Assert.False(store.Load()!.IsStale(now));
    }

    // --- the snapshot ---------------------------------------------------------------------------------------

    [Fact]
    public void TheSnapshot_IsBuiltIn_AndValid_AndKeepsYawbleAgentsDefault()
    {
        var snap = CatalogSnapshot.Document;
        Assert.Equal(1, snap.Schema);
        Assert.Contains(snap.Models, m => m.Agent == "yawble-agent" && m.Id == "gpt-5.4-mini" && m.State == "active");
        Assert.Contains(snap.Models, m => m.Agent == "grok" && m.Id == "grok-4-fast" && m.State == "retired");
        Assert.All(new[] { "opus", "sonnet", "haiku" }, a => Assert.Contains(snap.Models, m => m.Agent == "claude" && m.Id == a && m.Alias));
    }

    [Fact]
    public void Current_IsTheSnapshotWithNoCache_AndTheCacheAloneWithOne()
    {
        var (refresher, store, _, _) = Make(_ => Ok(Json()));
        Assert.True(refresher.Current().FromSnapshot);
        var body = B(Json(5));
        store.Save(body, CatalogJson.Parse(body, out _)!, null, DateTimeOffset.UtcNow);
        var cur = refresher.Current();
        Assert.False(cur.FromSnapshot);
        Assert.Equal(["m-1"], cur.Document.Models.Select(m => m.Id)); // snapshot rows are never mixed in
    }

    // --- the refresher --------------------------------------------------------------------------------------

    [Fact]
    public async Task Refresh_200_Stores_AndAnswersChanged()
    {
        var (r, store, _, clock) = Make(_ => Ok(Json(3)));
        var changed = 0;
        r.Changed += () => changed++;
        await r.RefreshAsync(CancellationToken.None);
        Assert.Equal(1, changed);
        Assert.Equal((3L, clock.Now), (store.Load()!.Document.Version, store.Load()!.Meta!.FetchedAt));
    }

    [Fact]
    public async Task Refresh_304_KeepsTheCopy_AndMovesOnlyTheTime()
    {
        var calls = 0;
        var (r, store, http, clock) = Make(_ => calls++ == 0 ? Ok(Json(3)) : new HttpResponseMessage(HttpStatusCode.NotModified));
        await r.RefreshAsync(CancellationToken.None);
        clock.Now = clock.Now.AddHours(30);
        await r.RefreshAsync(CancellationToken.None);
        Assert.Equal("\"cat-1-aa\"", http.Requests[1].Headers.GetValues("If-None-Match").Single());
        Assert.Equal(clock.Now, store.Load()!.Meta!.FetchedAt);
        Assert.Equal(3, store.Load()!.Document.Version);
    }

    [Fact]
    public async Task Refresh_SameContent_DoesNotRaiseChanged_ADifferentOne_Does()
    {
        var body = Json(3);
        var (r, _, _, _) = Make(_ => Ok(body));
        var changed = 0;
        r.Changed += () => changed++;
        await r.RefreshAsync(CancellationToken.None);
        await r.RefreshAsync(CancellationToken.None);
        Assert.Equal(1, changed);
        body = Json(2, model: "m-2"); // a lower version with different content still replaces (the server was rolled back)
        await r.RefreshAsync(CancellationToken.None);
        Assert.Equal(2, changed);
        Assert.Equal(["m-2"], r.Current().Document.Models.Select(m => m.Id));
    }

    [Fact]
    public async Task Refresh_AFailureOrBadPayload_KeepsTheCache()
    {
        var mode = 0;
        var (r, store, _, _) = Make(_ => mode switch { 0 => Ok(Json(3)), 1 => new HttpResponseMessage(HttpStatusCode.InternalServerError), _ => Ok("""{"schema":1,"models":[{"agent":"a","id":"x y"}]}""") });
        await r.RefreshAsync(CancellationToken.None);
        mode = 1;
        Assert.Equal(CatalogFetchKind.Failed, (await r.RefreshAsync(CancellationToken.None)).Kind);
        mode = 2;
        Assert.Equal(CatalogFetchKind.Failed, (await r.RefreshAsync(CancellationToken.None)).Kind);
        Assert.Equal(3, store.Load()!.Document.Version);
    }

    [Fact]
    public async Task Refresh_ANewerSchema_KeepsTheCache_AndLogsOnce()
    {
        var logs = new List<string>();
        var store = new CatalogStore(_dir);
        var r = new CatalogRefresher(store, new CatalogClient("https://example.test/c", new Fake(_ => Ok("""{"schema":2,"models":[]}"""))), new FakeTime(), log: logs.Add);
        await r.RefreshAsync(CancellationToken.None);
        await r.RefreshAsync(CancellationToken.None);
        Assert.Single(logs, l => l.Contains("newer format"));
        Assert.True(r.Current().FromSnapshot);
    }

    [Fact]
    public void Due_WhenMissing_OrOverADayOld()
    {
        var (r, store, _, clock) = Make(_ => Ok(Json()));
        Assert.True(r.Due());
        var body = B(Json());
        store.Save(body, CatalogJson.Parse(body, out _)!, null, clock.Now.AddHours(-23));
        Assert.False(r.Due());
        store.Touch(clock.Now.AddHours(-24));
        Assert.True(r.Due());
    }

    [Fact]
    public async Task Run_FetchesAtStartWhenDue_ThenDailyWithJitter_AndBacksOffOnFailure()
    {
        var calls = 0;
        var fail = false;
        var store = new CatalogStore(_dir);
        var http = new Fake(_ => { calls++; return fail ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Ok(Json(calls, model: "m" + calls), "\"e" + calls + "\""); });
        var clock = new FakeTime();
        var r = new CatalogRefresher(store, new CatalogClient("https://example.test/c", http), clock, () => 0.5);
        using var cts = new CancellationTokenSource();
        var run = r.RunAsync(cts.Token);
        await Until(() => calls == 1);
        // 24 h + half an hour of jitter: not yet at 24 h, then fetched.
        clock.Advance(TimeSpan.FromHours(24));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(1, calls);
        clock.Advance(TimeSpan.FromMinutes(30));
        await Until(() => calls == 2);
        fail = true;
        clock.Advance(TimeSpan.FromHours(24.5));
        await Until(() => calls == 3);
        clock.Advance(TimeSpan.FromSeconds(59));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(3, calls);
        clock.Advance(TimeSpan.FromSeconds(1)); // 1 minute
        await Until(() => calls == 4);
        clock.Advance(TimeSpan.FromMinutes(1.9)); // the next wait is 2 minutes
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(4, calls);
        clock.Advance(TimeSpan.FromMinutes(0.1));
        await Until(() => calls == 5);
        Assert.Equal(2, store.Load()!.Document.Version); // the failures kept the last good copy
        cts.Cancel();
        await run;
    }

    [Fact]
    public async Task Run_WithAFreshCache_DoesNotFetchAtStart()
    {
        var calls = 0;
        var store = new CatalogStore(_dir);
        var clock = new FakeTime();
        var body = B(Json());
        store.Save(body, CatalogJson.Parse(body, out _)!, null, clock.Now.AddHours(-2));
        var r = new CatalogRefresher(store, new CatalogClient("https://example.test/c", new Fake(_ => { calls++; return Ok(Json(2)); })), clock, () => 0);
        using var cts = new CancellationTokenSource();
        var run = r.RunAsync(cts.Token);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Equal(0, calls);
        clock.Advance(TimeSpan.FromHours(22));
        await Until(() => calls == 1);
        cts.Cancel();
        await run;
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++) await Task.Delay(25, TestContext.Current.CancellationToken);
        Assert.True(done());
    }

    private const string BothGrokIds = """{"schema":1,"version":3,"agents":[{"id":"grok","name":"Grok","billing":"api"},{"id":"grok-unified","name":"Grok (unified)","billing":"api"}],"models":[{"agent":"grok","id":"grok-4.7-build-fast"},{"agent":"grok","id":"grok-4-fast","state":"retired"},{"agent":"grok","id":"grok-4.7","description":"old"},{"agent":"grok-unified","id":"grok-4.7","description":"new"},{"agent":"grok-unified","id":"grok-4.6"},{"agent":"grok-unified","id":"grok-4.5"}]}""";

    [Fact]
    public void OneGrok_ACatalogListingBothIds_GivesOneGrok_WithTheGrokUnifiedRowsWinning()
    {
        var doc = CatalogJson.Parse(B(BothGrokIds), out var error);
        Assert.NotNull(doc);
        Assert.Null(error);
        var agent = Assert.Single(doc!.Agents);
        Assert.Equal(("grok", "Grok"), (agent.Id, agent.Name));
        Assert.DoesNotContain(doc.Models, m => m.Agent == "grok-unified");
        Assert.Equal(["grok-4.7", "grok-4.6", "grok-4.5", "grok-4-fast"], doc.Models.Where(m => m.Agent == "grok").Select(m => m.Id).ToArray());
        Assert.Equal("new", doc.Models.Single(m => m.Id == "grok-4.7").Description);
        Assert.DoesNotContain(doc.Models, m => m.Id == "grok-4.7-build-fast" && m.State == "active");
        Assert.Equal("retired", doc.Models.Single(m => m.Id == "grok-4-fast").State);
        Assert.DoesNotContain(doc.Agents, a => a.Name.Contains("unified", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void OneGrok_ACatalogWithOnlyGrok_IsUnchanged_AndOnlyGrokUnifiedBecomesGrok()
    {
        const string only = """{"schema":1,"agents":[{"id":"grok","name":"Grok","billing":"api"}],"models":[{"agent":"grok","id":"grok-4.7-build-fast"},{"agent":"grok","id":"grok-4.7"}]}""";
        var doc = CatalogJson.Parse(B(only), out _)!;
        Assert.Equal(["grok-4.7-build-fast", "grok-4.7"], doc.Models.Select(m => m.Id).ToArray());
        const string unifiedOnly = """{"schema":1,"agents":[{"id":"grok-unified","name":"Grok (unified)","billing":"api"}],"models":[{"agent":"grok-unified","id":"grok-4.7"}]}""";
        var one = CatalogJson.Parse(B(unifiedOnly), out _)!;
        Assert.Equal(("grok", "Grok"), (one.Agents.Single().Id, one.Agents.Single().Name));
        Assert.Equal("grok", one.Models.Single().Agent);
    }

    [Fact]
    public void OneGrok_TheSnapshot_ListsGrokAlone_WithThe2xModels_AndNothingSaysUnified()
    {
        var snap = CatalogSnapshot.Document;
        Assert.DoesNotContain(snap.Agents, a => a.Id == "grok-unified" || a.Name.Contains("unified", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(snap.Models, m => m.Agent == "grok-unified");
        Assert.Equal(["grok-4.7", "grok-4.6", "grok-4.5"], snap.Models.Where(m => m.Agent == "grok" && m.State == "active").Select(m => m.Id).ToArray());
    }

    [Fact]
    public void OneGrok_ACachedCatalogListingBothIds_IsReadAsOneGrok_AndTheFileIsNotRewritten()
    {
        var dir = Directory.CreateTempSubdirectory("catgrok").FullName;
        try
        {
            var store = new CatalogStore(dir);
            var body = B(BothGrokIds);
            store.Save(body, CatalogJson.Parse(body, out _)!, "\"e\"", DateTimeOffset.UtcNow);
            var state = store.Load()!;
            Assert.DoesNotContain(state.Document.Models, m => m.Agent == "grok-unified");
            Assert.Equal(body, File.ReadAllBytes(Path.Combine(dir, "catalog.json")));
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }
}
