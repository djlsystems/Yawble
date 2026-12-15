using System.Net;
using System.Text;
using Yawble.Core.Agents;
using Xunit;

namespace Yawble.Core.Tests.Agents;

internal sealed class CatalogClock(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;
    public override DateTimeOffset GetUtcNow() => Now;
}

internal sealed class CatalogFake : HttpMessageHandler
{
    public Func<HttpRequestMessage, HttpResponseMessage> Answer { get; set; } = _ => new(HttpStatusCode.InternalServerError);
    public List<HttpRequestMessage> Seen { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Seen.Add(request);
        return Task.FromResult(Answer(request));
    }
}

public class CatalogDesktopTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("catalog").FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private static readonly DateTimeOffset T0 = new(2026, 12, 15, 4, 0, 0, TimeSpan.Zero);

    private static string Body(int version = 1, string extraModel = "", string price = "\"price\":{\"input\":1.5,\"cachedInput\":0.15,\"output\":6},\"blended\":2.6") =>
        "{\"schema\":1,\"version\":" + version + ",\"generatedAt\":\"2026-12-15T04:00:00Z\"," +
        "\"agents\":[{\"id\":\"codex\",\"name\":\"Codex\",\"billing\":\"api\"}]," +
        "\"models\":[{\"agent\":\"codex\",\"id\":\"m-one\",\"name\":\"M One\",\"maker\":\"Maker\",\"tier\":\"premium\",\"state\":\"active\"," + price + ",\"description\":\"d\"}" + extraModel + "]}";

    private static byte[] B(string s) => Encoding.UTF8.GetBytes(s);

    private static HttpResponseMessage Ok(string body, string? etag = "\"cat-1-aa\"")
    {
        var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (etag is not null) r.Headers.TryAddWithoutValidation("ETag", etag);
        return r;
    }

    // ---- parser

    [Fact]
    public void Parser_ReadsAValidCatalog()
    {
        Assert.True(CatalogParser.TryParse(B(Body()), out var doc, out _));
        var row = Assert.Single(doc!.Rows);
        Assert.Equal(("codex", "m-one", "premium", "active"), (row.Agent, row.Id, row.Tier, row.State));
        Assert.Equal(2.6, row.Blended);
        Assert.Equal(0.15, row.Price.CachedInput);
        Assert.Equal("Codex", Assert.Single(doc.Agents).Name);
    }

    [Theory]
    [InlineData("{\"schema\":2,\"version\":1,\"models\":[]}")]
    [InlineData("{\"schema\":1,\"models\":[]}")]
    [InlineData("{\"schema\":1,\"version\":1}")]
    [InlineData("[]")]
    [InlineData("not json")]
    [InlineData("")]
    public void Parser_RejectsABadShape(string body) => Assert.False(CatalogParser.TryParse(B(body), out _, out _));

    [Theory]
    [InlineData("\"price\":{\"input\":-1,\"output\":2}")]
    [InlineData("\"price\":{\"input\":1,\"output\":\"x\"}")]
    [InlineData("\"price\":5")]
    [InlineData("\"blended\":-0.5")]
    public void Parser_RejectsABadPrice(string price) => Assert.False(CatalogParser.TryParse(B(Body(price: price)), out _, out _));

    [Fact]
    public void Parser_RejectsABadIdADuplicateAndAnUnknownState()
    {
        const string Row = "{\"agent\":\"codex\",\"id\":\"{0}\",\"state\":\"{1}\"}";
        Assert.False(CatalogParser.TryParse(B(Body(extraModel: "," + Row.Replace("{0}", "bad id!").Replace("{1}", "active"))), out _, out _));
        Assert.False(CatalogParser.TryParse(B(Body(extraModel: "," + Row.Replace("{0}", "m-one").Replace("{1}", "active"))), out _, out _));
        Assert.False(CatalogParser.TryParse(B(Body(extraModel: "," + Row.Replace("{0}", "m-two").Replace("{1}", "weird"))), out _, out _));
        Assert.True(CatalogParser.TryParse(B(Body(extraModel: "," + Row.Replace("{0}", "m-two").Replace("{1}", "retired"))), out var doc, out _));
        Assert.Equal(2, doc!.Rows.Count);
    }

    [Fact]
    public void Parser_AnUnknownTierIsUntieredAndAMissingPriceIsNull()
    {
        var body = Body(extraModel: ",{\"agent\":\"codex\",\"id\":\"m-two\",\"tier\":\"platinum\"}");
        Assert.True(CatalogParser.TryParse(B(body), out var doc, out _));
        var row = doc!.Rows[1];
        Assert.Null(row.Tier);
        Assert.Null(row.Price.Input);
        Assert.Null(row.Blended);
        Assert.Equal("active", row.State);
    }

    [Fact]
    public void Parser_RejectsTooManyModelsAndAnOversizedBody()
    {
        var many = string.Concat(Enumerable.Range(0, CatalogParser.MaxModels).Select(i => $",{{\"agent\":\"codex\",\"id\":\"x{i}\"}}"));
        Assert.False(CatalogParser.TryParse(B(Body(extraModel: many)), out _, out _));
        Assert.False(CatalogParser.TryParse(new byte[CatalogParser.MaxBytes + 1], out _, out _));
        Assert.False(CatalogParser.TryParse(B(Body(extraModel: ",{\"agent\":\"codex\",\"id\":\"y\",\"description\":\"" + new string('d', 2001) + "\"}")), out _, out _));
    }

    // ---- snapshot

    [Fact]
    public void Snapshot_IsValidAndCarriesTheDefaultsThatMustWorkOffline()
    {
        var doc = CatalogSnapshot.Document;
        Assert.Equal(1, doc.Schema);
        Assert.Contains(doc.Rows, r => r.Agent == "yawble-agent" && r.State == "active");
        Assert.Contains(doc.Rows, r => r.Agent == "grok" && r.State == "retired");
        Assert.Contains(doc.Rows, r => r.Agent == "claude" && r.Alias);
        Assert.All(doc.Rows, r => Assert.True(AgentModels.IsValidModel(r.Id)));
        foreach (var id in Yawble.Core.Policy.AgentClis.Ids) Assert.Contains(doc.Agents, a => a.Id == id);
    }

    // ---- store

    [Fact]
    public void Store_WithNothingOnDisk_UsesTheSnapshot()
    {
        var store = new CatalogStore(Path.Combine(_dir, "none"));
        Assert.Equal(CatalogOrigin.Snapshot, store.Current.Origin);
        Assert.False(store.IsStale);
        Assert.Null(store.CacheInfo());
    }

    [Fact]
    public void Store_SavesAtomically_AndAnotherStoreReadsIt()
    {
        var clock = new CatalogClock(T0);
        var store = new CatalogStore(_dir, clock);
        var body = B(Body(7));
        CatalogParser.TryParse(body, out var doc, out _);
        Assert.True(store.Save(body, doc!, "\"cat-7-x\""));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));

        var again = new CatalogStore(_dir, clock);
        Assert.Equal(CatalogOrigin.Cache, again.Current.Origin);
        Assert.Equal(7, again.Current.Doc.Version);
        Assert.Equal("\"cat-7-x\"", again.CacheInfo()!.Value.ETag);
        Assert.Equal(T0, again.CacheInfo()!.Value.FetchedAt);
        // The cache replaces the snapshot whole: nothing of the snapshot is in it.
        Assert.Single(again.Current.Doc.Rows);
    }

    [Fact]
    public void Store_TheSameContentOnlyMovesTheFetchTime_AndRaisesNoChange()
    {
        var clock = new CatalogClock(T0);
        var store = new CatalogStore(_dir, clock);
        var body = B(Body());
        CatalogParser.TryParse(body, out var doc, out _);
        var changes = 0;
        store.Changed += () => changes++;
        Assert.True(store.Save(body, doc!, "\"a\""));
        clock.Now = T0.AddHours(25);
        Assert.False(store.Save(body, doc!, "\"a\""));
        Assert.Equal(1, changes);
        Assert.Equal(T0.AddHours(25), store.CacheInfo()!.Value.FetchedAt);
        // A different hash replaces it even when the version is not higher.
        var other = B(Body(price: "\"price\":{\"input\":9,\"output\":9}"));
        CatalogParser.TryParse(other, out var doc2, out _);
        Assert.True(store.Save(other, doc2!, "\"b\""));
        Assert.Equal(2, changes);
    }

    [Fact]
    public void Store_ACorruptOrOversizedFileIsIgnoredNotDeleted()
    {
        File.WriteAllText(Path.Combine(_dir, CatalogStore.BodyFile), "{ broken");
        var store = new CatalogStore(_dir);
        Assert.Equal(CatalogOrigin.Snapshot, store.Current.Origin);
        Assert.True(File.Exists(Path.Combine(_dir, CatalogStore.BodyFile)));

        File.WriteAllBytes(Path.Combine(_dir, CatalogStore.BodyFile), new byte[CatalogParser.MaxBytes + 10]);
        Assert.Equal(CatalogOrigin.Snapshot, store.Reload().Origin);
    }

    [Fact]
    public void Store_AMetaThatDoesNotMatchTheBodyGivesNoETag_AndACorruptMetaStillLoads()
    {
        var store = new CatalogStore(_dir, new CatalogClock(T0));
        var body = B(Body());
        CatalogParser.TryParse(body, out var doc, out _);
        store.Save(body, doc!, "\"a\"");
        File.WriteAllText(Path.Combine(_dir, CatalogStore.MetaFile), "{\"etag\":\"\\\"a\\\"\",\"hash\":\"0000000000000000\",\"fetchedAt\":\"2026-12-15T04:00:00Z\"}");
        Assert.Null(store.Reload().ETag);
        File.WriteAllText(Path.Combine(_dir, CatalogStore.MetaFile), "garbage");
        var s = store.Reload();
        Assert.Equal(CatalogOrigin.Cache, s.Origin);
        Assert.Null(s.ETag);
    }

    [Fact]
    public void Store_IsStaleAfterSevenDays()
    {
        var clock = new CatalogClock(T0);
        var store = new CatalogStore(_dir, clock);
        var body = B(Body());
        CatalogParser.TryParse(body, out var doc, out _);
        store.Save(body, doc!, null);
        clock.Now = T0.AddDays(7).AddMinutes(-1);
        Assert.False(store.IsStale);
        clock.Now = T0.AddDays(7).AddMinutes(1);
        Assert.True(store.IsStale);
    }

    [Fact]
    public void Store_AnUnwritableFolderStillKeepsTheCatalogInMemory()
    {
        var blocker = Path.Combine(_dir, "file");
        File.WriteAllText(blocker, "x");
        var store = new CatalogStore(Path.Combine(blocker, "sub"), new CatalogClock(T0));
        var body = B(Body(3));
        CatalogParser.TryParse(body, out var doc, out _);
        Assert.True(store.Save(body, doc!, null));
        Assert.Equal(3, store.Current.Doc.Version);
    }

    // ---- client

    private static CatalogClient Client(CatalogFake fake, Action<string>? log = null) => new("https://cloud.test/api/catalog/models", fake, log: log);

    [Fact]
    public async Task Client_200_ReturnsTheBodyAndETag()
    {
        var fake = new CatalogFake { Answer = _ => Ok(Body(5)) };
        var r = await Client(fake).FetchAsync(null, TestContext.Current.CancellationToken);
        Assert.Equal(CatalogFetchKind.Updated, r.Kind);
        Assert.Equal(5, r.Doc!.Version);
        Assert.Equal("\"cat-1-aa\"", r.ETag);
        Assert.False(fake.Seen[0].Headers.Contains("If-None-Match"));
    }

    [Fact]
    public async Task Client_SendsIfNoneMatch_AndA304KeepsTheCache()
    {
        var fake = new CatalogFake { Answer = _ => new(HttpStatusCode.NotModified) };
        var r = await Client(fake).FetchAsync("\"cat-1-aa\"", TestContext.Current.CancellationToken);
        Assert.Equal(CatalogFetchKind.NotModified, r.Kind);
        Assert.Equal("\"cat-1-aa\"", fake.Seen[0].Headers.GetValues("If-None-Match").Single());
    }

    [Theory]
    [InlineData(500)]
    [InlineData(503)]
    [InlineData(429)]
    public async Task Client_AServerFaultIsUnavailable(int status)
    {
        var fake = new CatalogFake { Answer = _ => new((HttpStatusCode)status) };
        Assert.Equal(CatalogFetchKind.Unavailable, (await Client(fake).FetchAsync(null, TestContext.Current.CancellationToken)).Kind);
    }

    [Fact]
    public async Task Client_ATimeoutAndANetworkErrorAreUnavailable()
    {
        var lines = new List<string>();
        var fake = new CatalogFake { Answer = _ => throw new HttpRequestException("secret-host-name") };
        Assert.Equal(CatalogFetchKind.Unavailable, (await Client(fake, lines.Add).FetchAsync(null, TestContext.Current.CancellationToken)).Kind);
        // The log names the exception type only: no host, path or message.
        Assert.DoesNotContain(lines, l => l.Contains("secret-host-name") || l.Contains("cloud.test"));

        var slow = new SlowHandler();
        var client = new CatalogClient("https://cloud.test/x", slow, TimeSpan.FromMilliseconds(50));
        Assert.Equal(CatalogFetchKind.Unavailable, (await client.FetchAsync(null, TestContext.Current.CancellationToken)).Kind);
    }

    private sealed class SlowHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task Client_AnInvalidOrOversizedBodyIsRejectedWhole()
    {
        var fake = new CatalogFake { Answer = _ => Ok("{\"schema\":1,\"version\":1,\"models\":[{\"agent\":\"a\",\"id\":\"ok\"},{\"agent\":\"a\",\"id\":\"bad id\"}]}") };
        Assert.Equal(CatalogFetchKind.Rejected, (await Client(fake).FetchAsync(null, TestContext.Current.CancellationToken)).Kind);

        fake.Answer = _ => Ok(new string(' ', CatalogParser.MaxBytes + 1));
        Assert.Equal(CatalogFetchKind.Rejected, (await Client(fake).FetchAsync(null, TestContext.Current.CancellationToken)).Kind);

        fake.Answer = _ => new(HttpStatusCode.Found);
        Assert.Equal(CatalogFetchKind.Rejected, (await Client(fake).FetchAsync(null, TestContext.Current.CancellationToken)).Kind);
    }

    [Fact]
    public async Task Client_SendsNoCredential_OnlyThePlainHeaders()
    {
        var fake = new CatalogFake { Answer = _ => Ok(Body()) };
        await Client(fake).FetchAsync("\"e\"", TestContext.Current.CancellationToken);
        var headers = fake.Seen.Single().Headers.Select(h => h.Key).ToList();
        Assert.Empty(headers.Except(["Accept", "User-Agent", "If-None-Match"], StringComparer.OrdinalIgnoreCase));
        Assert.Null(fake.Seen[0].Headers.Authorization);
        Assert.Equal("cloud.test", fake.Seen[0].RequestUri!.Host);
        Assert.Equal("", fake.Seen[0].RequestUri!.Query);
    }

    [Fact]
    public void Client_RefusesAPlainHttpEndpointExceptOnLoopback()
    {
        Assert.Throws<ArgumentException>(() => new CatalogClient("http://cloud.test/x"));
        _ = new CatalogClient("http://127.0.0.1:5000/x");
    }

    // ---- refresher

    private (CatalogRefresher R, CatalogStore S, CatalogFake F, CatalogClock C) Rig(double jitter = 0)
    {
        var clock = new CatalogClock(T0);
        var store = new CatalogStore(_dir, clock);
        var fake = new CatalogFake { Answer = _ => Ok(Body(1)) };
        return (new CatalogRefresher(store, Client(fake), clock, delay: (_, _) => Task.CompletedTask, random: () => jitter), store, fake, clock);
    }

    [Fact]
    public void Refresher_FetchesAtOnceWithNoCacheAndWhenOlderThanADay_ElseWaitsTheRestPlusJitter()
    {
        var (r, store, _, clock) = Rig(0.5);
        Assert.Equal(TimeSpan.Zero, r.NextWait());
        var body = B(Body());
        CatalogParser.TryParse(body, out var doc, out _);
        store.Save(body, doc!, null);
        clock.Now = T0.AddHours(10);
        Assert.Equal(TimeSpan.FromHours(14) + TimeSpan.FromMinutes(30), r.NextWait());
        clock.Now = T0.AddHours(24);
        Assert.Equal(TimeSpan.Zero, r.NextWait());
        clock.Now = T0.AddHours(30);
        Assert.Equal(TimeSpan.Zero, r.NextWait());
    }

    [Fact]
    public void Refresher_TheJitterIsNeverOverAnHour()
    {
        var (r, store, _, _) = Rig(5.0);
        var body = B(Body());
        CatalogParser.TryParse(body, out var doc, out _);
        store.Save(body, doc!, null);
        Assert.Equal(CatalogRefresher.Interval + CatalogRefresher.MaxJitter, r.NextWait());
    }

    [Fact]
    public async Task Refresher_BacksOffFromAMinuteDoublingToSixHours_AndKeepsTheCache()
    {
        var (r, store, fake, _) = Rig();
        var body = B(Body(4));
        CatalogParser.TryParse(body, out var doc, out _);
        store.Save(body, doc!, null);
        fake.Answer = _ => new(HttpStatusCode.ServiceUnavailable);
        var waits = new List<TimeSpan>();
        for (var i = 0; i < 12; i++)
        {
            Assert.Equal(CatalogRefreshResult.Failed, await r.RefreshNowAsync(TestContext.Current.CancellationToken));
            waits.Add(r.NextWait());
        }
        Assert.Equal(TimeSpan.FromMinutes(1), waits[0]);
        Assert.Equal(TimeSpan.FromMinutes(2), waits[1]);
        Assert.Equal(TimeSpan.FromMinutes(4), waits[2]);
        Assert.Equal(CatalogRefresher.MaxRetry, waits[^1]);
        Assert.All(waits, w => Assert.True(w <= CatalogRefresher.MaxRetry));
        Assert.Equal(4, store.Current.Doc.Version);

        fake.Answer = _ => Ok(Body(4));
        Assert.Equal(CatalogRefreshResult.Unchanged, await r.RefreshNowAsync(TestContext.Current.CancellationToken));
        Assert.Equal(0, r.Failures);
    }

    [Fact]
    public async Task Refresher_AnInvalidAnswerKeepsTheCacheAndCountsAsAFailure()
    {
        var (r, store, fake, _) = Rig();
        Assert.Equal(CatalogRefreshResult.Changed, await r.RefreshNowAsync(TestContext.Current.CancellationToken));
        fake.Answer = _ => Ok("{\"schema\":9,\"version\":99,\"models\":[]}");
        Assert.Equal(CatalogRefreshResult.Failed, await r.RefreshNowAsync(TestContext.Current.CancellationToken));
        Assert.Equal(1, store.Current.Doc.Version);
        Assert.Equal(1, r.Failures);
    }

    [Fact]
    public async Task Refresher_ThePressSendsTheStoredETag_AndA304TouchesTheFetchTime()
    {
        var (r, store, fake, clock) = Rig();
        Assert.Equal(CatalogRefreshResult.Changed, await r.RefreshNowAsync(TestContext.Current.CancellationToken));
        clock.Now = T0.AddHours(25);
        fake.Answer = _ => new(HttpStatusCode.NotModified);
        Assert.Equal(CatalogRefreshResult.Unchanged, await r.RefreshNowAsync(TestContext.Current.CancellationToken));
        Assert.Equal("\"cat-1-aa\"", fake.Seen[1].Headers.GetValues("If-None-Match").Single());
        Assert.Equal(T0.AddHours(25), store.CacheInfo()!.Value.FetchedAt);
    }

    [Fact]
    public async Task Refresher_RunFetchesThenWaitsADayAndStopsOnCancel()
    {
        var clock = new CatalogClock(T0);
        var store = new CatalogStore(_dir, clock);
        var fake = new CatalogFake { Answer = _ => Ok(Body(1)) };
        using var cts = new CancellationTokenSource();
        var waits = new List<TimeSpan>();
        var r = new CatalogRefresher(store, Client(fake), clock, delay: (w, _) => { waits.Add(w); cts.Cancel(); return Task.FromCanceled(cts.Token); }, random: () => 0);
        await r.RunAsync(cts.Token);
        Assert.Single(fake.Seen);
        Assert.Equal(CatalogRefresher.Interval, Assert.Single(waits));
    }
}
