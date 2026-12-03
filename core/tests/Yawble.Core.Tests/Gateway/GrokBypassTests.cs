using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Yawble.Core.Credentials;
using Yawble.Core.Gateway;
using Xunit;

namespace Yawble.Core.Tests.Gateway;

/// <summary>
/// grok.yawble.internal offers and allows only Grok models: its /v1/models reply keeps only grok-* ids (in order, other
/// fields as they were), and a model request naming another model is refused 403 before anything goes upstream, while a
/// Grok model goes upstream with the session token. Fakes only: the in-memory gateway and fake upstream, fake secrets.
/// </summary>
public class GrokBypassTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<GatewayFixture> GrokFixtureAsync()
    {
        var f = await GatewayFixture.StartAsync();
        FakeSecrets.WriteGrokAuth(f.GrokHome, FakeSecrets.GrokSession1, f.Clock.Now.AddHours(1));
        f.Credentials.Set(CredentialSlot.XaiApiKey, FakeSecrets.XaiKey);
        f.Credentials.Set(CredentialSlot.ClaudeSetupToken, FakeSecrets.SetupToken);
        f.Upstream.ReleaseStream(); // model calls answer at once
        return f;
    }

    private static async Task<(HttpStatusCode Status, string Body, HttpResponseMessage Response)> GetAsync(HttpClient http, RunGateway gateway, string vhost, string path = "/v1/models")
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"http://{vhost}{path}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", gateway.Token.Value);
        var resp = await http.SendAsync(req, Ct);
        return (resp.StatusCode, await resp.Content.ReadAsStringAsync(Ct), resp);
    }

    private static async Task<(HttpStatusCode Status, string Body)> PostAsync(HttpClient http, RunGateway gateway, HttpContent content,
        string path = "/v1/chat/completions", bool chunked = false, string vhost = Vhosts.Grok)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"http://{vhost}{path}") { Content = content };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", gateway.Token.Value);
        if (chunked) req.Headers.TransferEncodingChunked = true;
        using var resp = await http.SendAsync(req, Ct);
        return (resp.StatusCode, await resp.Content.ReadAsStringAsync(Ct));
    }

    private static string Message(string answer)
    {
        using var doc = JsonDocument.Parse(answer);
        return doc.RootElement.GetProperty("error").GetProperty("message").GetString()!;
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    private static ByteArrayContent Gzip(string json, string encoding = "gzip")
    {
        var ms = new MemoryStream();
        using (var z = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true)) z.Write(Encoding.UTF8.GetBytes(json));
        var content = new ByteArrayContent(ms.ToArray());
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        content.Headers.TryAddWithoutValidation("Content-Encoding", encoding);
        return content;
    }

    private static string[] Ids(string json, string list = "data")
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement : doc.RootElement.GetProperty(list);
        return [.. root.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString()! : e.GetProperty("id").GetString()!)];
    }

    [Theory]
    [InlineData("{\"model\":\"grok-4.7\\u0000\"}", 403)]
    [InlineData("{\"model\":\"\\u0067rok-4.7\"}", 200)]
    [InlineData("{\"metadata\":{\"model\":\"claude-x\"},\"model\":\"grok-4.7\"}", 200)]
    [InlineData("{\"metadata\":{\"model\":\"grok-4.7\"},\"model\":\"claude-x\"}", 403)]
    [InlineData("{\"model\":\"grok-4.7\",\"model\":\"claude-x\"}", 403)]
    [InlineData("{\"model\":\"claude-x\",\"model\":\"grok-4.7\"}", 403)]
    [InlineData("", 200)]
    public async Task RequestEdges(string body, int expected)
    {
        await using var f = await GrokFixtureAsync();
        await using var g = f.StartRun(21);
        using var http = ProxyClient.For(g);
        Assert.Equal(expected, (int)(await PostAsync(http,g,Json(body))).Status);
        if(expected == 403) Assert.Empty(f.Upstream.Requests);
        Assert.Equal(HttpStatusCode.OK,(await PostAsync(http,g,Json("{\"model\":\"grok-4.7\"}"))).Status);
        Assert.Equal("Bearer " + FakeSecrets.GrokSession1, f.Upstream.Requests.Last().Authorization);
    }
    [Theory]
    [InlineData("GZIP",200)]
    [InlineData(" gzip ",200)]
    [InlineData("gzip, identity",403)]
    public async Task EncodingEdges(string encoding,int expected)
    {
        await using var f = await GrokFixtureAsync();
        await using var g = f.StartRun(22);
        using var http = ProxyClient.For(g);
        Assert.Equal(expected,(int)(await PostAsync(http,g,Gzip("{\"model\":\"grok-4.7\"}",encoding))).Status);
        Assert.Equal(HttpStatusCode.OK,(await PostAsync(http,g,Json("{\"model\":\"grok-4.7\"}"))).Status);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OversizedList(bool gzip)
    {
        await using var f = await GrokFixtureAsync();
        f.Upstream.V1ModelsGzip = gzip;
        f.Upstream.V1ModelsJson = "{\"data\":[{\"id\":\"grok-4.7\",\"pad\":\"" + new string('x', gzip ? 17*1024*1024 : 3*1024*1024) + "\"}]}";
        await using var g = f.StartRun(23);
        using var http = ProxyClient.For(g);
        var result = await GetAsync(http,g,Vhosts.Grok);
        using(result.Response) Assert.Equal(HttpStatusCode.BadGateway,result.Status);
    }
    [Fact]
    public async Task ConflictingListIdentityMustNotOfferClaude()
    {
        await using var f = await GrokFixtureAsync();
        f.Upstream.V1ModelsJson = "{\"data\":[{\"id\":\"grok-x\",\"model\":\"claude-x\"}]}";
        await using var g = f.StartRun(24);
        using var http = ProxyClient.For(g);
        var result = await GetAsync(http,g,Vhosts.Grok);
        using(result.Response) Assert.DoesNotContain("claude-x",result.Body);
    }
    [Fact]
    public async Task ModelInLastWireChunkIsChecked()
    {
        await using var f = await GrokFixtureAsync();
        await using var g = f.StartRun(25);
        using var http = ProxyClient.For(g);
        var first = "{\"input\":\"hi\",";
        var last = "\"model\":\"claude-x\"}";
        var wire = "POST http://grok.yawble.internal/v1/chat/completions HTTP/1.1\r\nHost: grok.yawble.internal\r\nAuthorization: Bearer " + g.Token.Value + "\r\nTransfer-Encoding: chunked\r\nContent-Type: application/json\r\nConnection: close\r\n\r\n" + first.Length.ToString("X") + "\r\n" + first + "\r\n" + last.Length.ToString("X") + "\r\n" + last + "\r\n0\r\n\r\n";
        var result = await ProxyClient.RawAsync(g,wire);
        using(result.Client) Assert.Contains("403",result.StatusLine);
        Assert.Empty(f.Upstream.Requests);
        Assert.Equal(HttpStatusCode.OK,(await PostAsync(http,g,Json("{\"model\":\"grok-4.7\"}"))).Status);
    }
    [Theory]
    [InlineData("data")]
    [InlineData("models")]
    [InlineData("array")]
    public async Task IndependentIdentityMatrix(string shape)
    {
        string[] rejected = [
            """{"id":"grok-4.7","model":"claude-x"}""",
            """{"id":"grok-4.7","name":"claude-x"}""",
            """{"name":"grok-4.7","id":"claude-x"}""",
            """{"id":"grok-4.7","model":null}""",
            """{"id":"grok-4.7","model":27}""",
            """{"id":"grok-4.7","model":[]}""",
            """{"id":"grok-4.7","model":{}}""",
            """{"model":"grok-4.7","model":"claude-x"}""",
            """{"model":"claude-x","model":"grok-4.7"}""",
            """{"id":"grok-4.7","mo\u0064el":"claude-x"}""",
            """{"metadata":{"id":"grok-4.7"}}"""
        ];
        await using var f = await GrokFixtureAsync();
        await using var g = f.StartRun(26);
        using var http = ProxyClient.For(g);
        var array = "[" + string.Join(",", rejected) + """,{"id":"grok-4.7","model":"grok-4.7","name":"grok-4.7"},"grok-4.7","claude-x"]""";
        f.Upstream.V1ModelsJson = shape == "array" ? array : "{\"" + shape + "\":" + array + "}";
        var result = await GetAsync(http,g,Vhosts.Grok);
        using(result.Response)
        {
            Assert.Equal(HttpStatusCode.OK,result.Status);
            Assert.Equal(new[] {"grok-4.7","grok-4.7"},Ids(result.Body,shape));
        }
        var unchanged = await GetAsync(http,g,Vhosts.Xai);
        using(unchanged.Response) Assert.Equal(f.Upstream.V1ModelsJson,unchanged.Body);
    }
}
