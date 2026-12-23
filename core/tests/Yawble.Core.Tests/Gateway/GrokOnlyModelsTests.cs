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
public class GrokOnlyModelsTests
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
        content.Headers.ContentEncoding.Add(encoding);
        return content;
    }

    private static string[] Ids(string json, string list = "data")
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement : doc.RootElement.GetProperty(list);
        return [.. root.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString()! : e.GetProperty("id").GetString()!)];
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ModelList_KeepsOnlyGrokIds_InTheirOrder_OtherFieldsUntouched(bool gzip)
    {
        await using var f = await GrokFixtureAsync();
        f.Upstream.V1ModelsGzip = gzip;
        await using var gateway = f.StartRun(1);
        using var http = ProxyClient.For(gateway);

        var (status, body, resp) = await GetAsync(http, gateway, Vhosts.Grok);
        using (resp)
        {
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal(["grok-4.7", "grok-4.7-build-fast", "GROK-4.6", "grok-4.5"], Ids(body));
            Assert.Empty(resp.Content.Headers.ContentEncoding); // sent decoded, with its own length
            Assert.Equal(Encoding.UTF8.GetByteCount(body), resp.Content.Headers.ContentLength);
            Assert.Equal("application/json", resp.Content.Headers.ContentType?.MediaType);
            Assert.Equal("grok-session-1", resp.Headers.GetValues("x-fake-accepted").Single());
        }
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        Assert.Equal(["ok", "path", "accepted", "object", "data"], root.EnumerateObject().Select(p => p.Name));
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal("list", root.GetProperty("object").GetString());
        Assert.Equal("grok-session-1", root.GetProperty("accepted").GetString());
        var first = root.GetProperty("data")[0];
        Assert.Equal("model", first.GetProperty("object").GetString());
        Assert.Equal("xai", first.GetProperty("owned_by").GetString());
        foreach (var other in new[] { "claude", "gpt-", "composer", "xgrok", "grok4.7" }) Assert.DoesNotContain(other, body);

        // The session token went upstream, never the run token.
        var seen = Assert.Single(f.Upstream.Requests);
        Assert.Equal("Bearer " + FakeSecrets.GrokSession1, seen.Authorization);
        Assert.Contains(f.Log.Read(1), e => e.Kind == GatewayEventKinds.Forward && e.Vhost == Vhosts.Grok && e.Status == 200);
    }

    [Theory]
    [InlineData("""{"object":"list","data":[]}""", """{"object":"list","data":[]}""")]
    [InlineData("""{"data":[{"id":"claude-sonnet-5-5"},{"id":"gpt-5.6"}]}""", """{"data":[]}""")]
    [InlineData("""[]""", """[]""")]
    [InlineData("""["claude-sonnet-5-5","grok-4.7","composer-2.5","grok-4.6"]""", """["grok-4.7","grok-4.6"]""")]
    [InlineData("""{"models":[{"name":"kimi-k3"},{"name":"grok-4.5"}],"default":"claude-sonnet-5-5"}""", """{"models":[{"name":"grok-4.5"}],"default":"claude-sonnet-5-5"}""")]
    [InlineData("""{"data":[{"id":"grok-4.7","id":"claude-sonnet-5-5"},{"object":"model"},7,null,{"id":12},{"model":"grok-4.6"}]}""", """{"data":[{"model":"grok-4.6"}]}""")]
    [InlineData("\uFEFF{\"data\":[{\"id\":\"grok-4.7\"}]}","""{"data":[{"id":"grok-4.7"}]}""")]
    [InlineData("""{"data":[{"id":"grok-4.7","model":"GROK-4.7","name":"grok-4.7-build-fast"},{"name":"grok-4.6","name":"grok-4.6"}]}""",
                """{"data":[{"id":"grok-4.7","model":"GROK-4.7","name":"grok-4.7-build-fast"},{"name":"grok-4.6","name":"grok-4.6"}]}""")]
    public async Task ModelList_Shapes(string upstream, string expected)
    {
        await using var f = await GrokFixtureAsync();
        f.Upstream.V1ModelsJson = upstream;
        await using var gateway = f.StartRun(2);
        using var http = ProxyClient.For(gateway);

        var (status, body, resp) = await GetAsync(http, gateway, Vhosts.Grok);
        resp.Dispose();
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(expected, body);
    }

    [Fact]
    public async Task ConflictingListIdentityMustNotOfferClaude()
    {
        await using var f = await GrokFixtureAsync();
        f.Upstream.V1ModelsJson = "{\"data\":[{\"id\":\"grok-x\",\"model\":\"claude-x\"}]}";
        await using var g = f.StartRun(24);
        using var http = ProxyClient.For(g);
        var result = await GetAsync(http, g, Vhosts.Grok);
        using (result.Response) Assert.DoesNotContain("claude-x", result.Body);
    }

    private const string Backslash = "\\";

    /// <summary>Entries whose id, model or name disagree, or that name nothing: each is dropped.</summary>
    public static TheoryData<string> ConflictingEntries => new()
    {
        """{"id":"grok-x","model":"claude-x"}""",
        """{"id":"grok-x","name":"claude-x"}""",
        """{"model":"grok-x","name":"claude-x"}""",
        """{"name":"grok-x","id":"claude-x"}""",
        """{"id":"grok-x","model":null}""",
        """{"id":"grok-x","model":5}""",
        """{"id":"grok-x","model":["claude-x"]}""",
        """{"id":"grok-x","model":{"id":"claude-x"}}""",
        """{"id":null,"name":"grok-x"}""",
        """{"id":"grok-x","id":"claude-x"}""",
        """{"id":"claude-x","id":"grok-x"}""",
        """{"model":"grok-x","model":"claude-x"}""",
        """{"model":"claude-x","model":"grok-x"}""",
        """{"id":"grok-x","m""" + Backslash + """u006fdel":"claude-x"}""", // an escaped key is the same key
        """{"object":"model","owned_by":"claude-x"}""",
        """{"id":"grok-x","slug":"claude-x"}""",
        """{"slug":"claude-x","name":"grok-x"}""",
        """{"id":"grok-x","model_id":"claude-x"}""",
        """{"id":"grok-x","name":null}""",
        """{"id":"grok-x","display_name":"claude-x"}""",
        """{"id":"Claude Sonnet","name":"grok-x"}""", // a label is never an id
        """{"name":"Grok 4.7 Build Fast"}""",         // a label alone names no model
    };

    [Theory]
    [MemberData(nameof(ConflictingEntries))]
    public async Task ModelList_AnEntryWithAnyNonGrokIdModelOrName_IsDropped_InEveryShape(string entry)
    {
        await using var f = await GrokFixtureAsync();
        await using var gateway = f.StartRun(11);
        using var http = ProxyClient.For(gateway);

        const string grok = """{"id":"grok-4.7"}""";
        foreach (var (upstream, expected) in new[]
                 {
                     ($$"""{"data":[{{entry}},{{grok}}]}""", $$"""{"data":[{{grok}}]}"""),
                     ($$"""{"models":[{{grok}},{{entry}}]}""", $$"""{"models":[{{grok}}]}"""),
                     ($"[{entry},{grok}]", $"[{grok}]"),
                 })
        {
            f.Upstream.V1ModelsJson = upstream;
            var (status, body, resp) = await GetAsync(http, gateway, Vhosts.Grok);
            resp.Dispose();
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal(expected, body);
            Assert.DoesNotContain("claude-x", body);
        }
    }

    [Theory]
    [InlineData("""{"data":[{"id":"claude-sonnet-5-5"},""")]           // cut off
    [InlineData("""{"data":[{"id":"claude-sonnet-5-5"}]} trailing""")]  // JSON then text
    [InlineData("claude-sonnet-5-5\ngrok-4.7")]                       // not JSON
    [InlineData("")]                                                   // empty
    [InlineData("""{"list":[{"id":"claude-sonnet-5-5"}]}""")]          // no data/models array
    [InlineData("""{"data":{"id":"claude-sonnet-5-5"}}""")]            // data is not an array
    [InlineData("\"claude-sonnet-5-5\"")]                              // a bare string
    public async Task ModelList_ThatCannotBeChecked_IsNotPassedOn(string upstream)
    {
        await using var f = await GrokFixtureAsync();
        f.Upstream.V1ModelsJson = upstream;
        await using var gateway = f.StartRun(3);
        using var http = ProxyClient.For(gateway);

        var (status, body, resp) = await GetAsync(http, gateway, Vhosts.Grok);
        resp.Dispose();
        Assert.Equal(HttpStatusCode.BadGateway, status);
        Assert.Contains("the Grok model list could not be checked for Grok-only models", body);
        Assert.DoesNotContain("claude", body);
        Assert.Contains(f.Log.Read(3), e => e.Kind == GatewayEventKinds.UpstreamError && e.Vhost == Vhosts.Grok && e.Status == 502
                                            && e.Detail!.StartsWith("Grok model list not passed on: ", StringComparison.Ordinal));

        // The connection stays usable, and the next good list is filtered.
        f.Upstream.V1ModelsJson = null;
        var (again, list, resp2) = await GetAsync(http, gateway, Vhosts.Grok);
        resp2.Dispose();
        Assert.Equal(HttpStatusCode.OK, again);
        Assert.Equal(["grok-4.7", "grok-4.7-build-fast", "GROK-4.6", "grok-4.5"], Ids(list));
    }

    [Fact]
    public async Task ModelList_Refused401_PassesBackAsSent_AndOtherVhostsAreNotFiltered()
    {
        await using var f = await GrokFixtureAsync();
        await using var gateway = f.StartRun(4);
        using var http = ProxyClient.For(gateway);

        // xai.yawble.internal and model.yawble.internal: their lists pass unchanged (this card is grok.yawble.internal only).
        foreach (var vhost in new[] { Vhosts.Xai, Vhosts.Model })
        {
            var (status, body, resp) = await GetAsync(http, gateway, vhost);
            resp.Dispose();
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Contains("claude-sonnet-5-5", body);
            Assert.Contains("composer-2.5", body);
        }

        // An upstream error is not a list: passed back as sent.
        f.Upstream.RefuseAll = true;
        var (refused, error, r) = await GetAsync(http, gateway, Vhosts.Grok);
        r.Dispose();
        Assert.Equal(HttpStatusCode.Unauthorized, refused);
        Assert.Contains("invalid credential (fake upstream)", error);
    }

    public static TheoryData<string, string> NotGrok => new()
    {
        // body, the model the 403 names
        { """{"model":"claude-sonnet-5-5","messages":[]}""", "claude-sonnet-5-5" },
        { """{"model":"gpt-5.6","messages":[]}""", "gpt-5.6" },
        { """{"model":"composer-2.5","input":"hi"}""", "composer-2.5" },
        { """{"model":"kimi-k3","stream":true}""", "kimi-k3" },
        { """{"model":" grok-4.7"}""", " grok-4.7" },
        { """{"model":"grok-4.7 "}""", "grok-4.7 " },
        { """{"model":"xgrok-4.7"}""", "xgrok-4.7" },
        { """{"model":"grok4.7"}""", "grok4.7" },
        { """{"model":"grok-"}""", "grok-" },
        { """{"model":""}""", "" },
        { """{"model":"grok-4.7\nclaude"}""", "grok-4.7\nclaude" },
        { """{"model":null}""", "<null>" },
        { """{"model":47}""", "<number>" },
        { """{"model":["grok-4.7"]}""", "<array>" },
        // A repeated key: whichever one upstream reads, both must be Grok's.
        { """{"model":"grok-4.7","model":"claude-sonnet-5-5"}""", "claude-sonnet-5-5" },
        { """{"model":"claude-sonnet-5-5","model":"grok-4.7"}""", "claude-sonnet-5-5" },
        // An escaped key is the same key.
        { "{\"\\u006dodel\":\"gpt-5.6\"}", "gpt-5.6" },
    };

    [Theory]
    [MemberData(nameof(NotGrok))]
    public async Task ANonGrokModel_Is403BeforeUpstream_AndAGrokModelPassesWithTheSessionToken(string body, string named)
    {
        await using var f = await GrokFixtureAsync();
        await using var gateway = f.StartRun(5);
        using var http = ProxyClient.For(gateway);

        foreach (var path in new[] { "/v1/chat/completions", "/v1/responses" })
        {
            var (status, answer) = await PostAsync(http, gateway, Json(body), path);
            Assert.Equal(HttpStatusCode.Forbidden, status);
            using var doc = JsonDocument.Parse(answer);
            var message = doc.RootElement.GetProperty("error").GetProperty("message").GetString();
            Assert.Equal($"model '{named}' is not allowed: only Grok models (grok-*) are allowed for this team", message);
        }
        Assert.Empty(f.Upstream.Requests);
        var denied = f.Log.Read(5).Where(e => e.Kind == GatewayEventKinds.PathDenied).ToList();
        Assert.Equal(2, denied.Count);
        Assert.All(denied, e => Assert.True(e.Guardrail && e.Status == 403 && e.Vhost == Vhosts.Grok && e.Detail!.Contains("only Grok models")));

        // The same run: a Grok model goes upstream, with the session token swapped in for the run token.
        var (ok, streamed) = await PostAsync(http, gateway, Json("""{"model":"grok-4.7","stream":true,"messages":[]}"""));
        Assert.Equal(HttpStatusCode.OK, ok);
        Assert.Contains("event: message_stop", streamed);
        var seen = Assert.Single(f.Upstream.Requests);
        Assert.Equal("Bearer " + FakeSecrets.GrokSession1, seen.Authorization);
        Assert.Equal("""{"model":"grok-4.7","stream":true,"messages":[]}""", seen.Body);
        Assert.DoesNotContain(gateway.Token.Value, string.Join("\n", seen.Headers.Values) + seen.Body);
    }

    [Theory]
    [InlineData("grok-4.7")]
    [InlineData("GROK-4.7")]
    [InlineData("Grok-4.6")]
    [InlineData("grok-4.5")]
    [InlineData("grok-4.7-build-fast")]
    [InlineData("grok-4.7[fast=true]")]
    public async Task GrokModels_AnyCase_GoUpstream(string model)
    {
        await using var f = await GrokFixtureAsync();
        await using var gateway = f.StartRun(6);
        using var http = ProxyClient.For(gateway);

        var (status, _) = await PostAsync(http, gateway, Json($$"""{"model":"{{model}}","input":"hi"}"""), "/v1/responses");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("Bearer " + FakeSecrets.GrokSession1, Assert.Single(f.Upstream.Requests).Authorization);
    }

    [Fact]
    public async Task AStreamingChunkedBody_IsCheckedWhole()
    {
        await using var f = await GrokFixtureAsync();
        await using var gateway = f.StartRun(7);
        using var http = ProxyClient.For(gateway);

        // A streaming request sent with Transfer-Encoding: chunked, the model after a long prefix.
        var pad = new string('x', 40_000);
        var (refused, answer) = await PostAsync(http, gateway, Json($$"""{"input":"{{pad}}","stream":true,"model":"claude-sonnet-5-5"}"""), chunked: true);
        Assert.Equal(HttpStatusCode.Forbidden, refused);
        Assert.StartsWith("model 'claude-sonnet-5-5' is not allowed", Message(answer));
        Assert.Empty(f.Upstream.Requests);

        var (ok, streamed) = await PostAsync(http, gateway, Json($$"""{"input":"{{pad}}","stream":true,"model":"grok-4.7"}"""), chunked: true);
        Assert.Equal(HttpStatusCode.OK, ok);
        Assert.Contains("event: message_start", streamed);
        Assert.Contains("\"model\":\"grok-4.7\"", Assert.Single(f.Upstream.Requests).Body);
    }

    [Fact]
    public async Task ACompressedBody_IsDecodedToCheck_AndOneThatCannotBeReadIsRefused()
    {
        await using var f = await GrokFixtureAsync();
        await using var gateway = f.StartRun(8);
        using var http = ProxyClient.For(gateway);

        var (gz, gzAnswer) = await PostAsync(http, gateway, Gzip("""{"model":"gpt-5.6"}"""));
        Assert.Equal(HttpStatusCode.Forbidden, gz);
        Assert.StartsWith("model 'gpt-5.6' is not allowed", Message(gzAnswer));

        // An encoding the gateway does not decode, a body that is not what it says, or two encodings: not checkable, refused.
        var zstd = new ByteArrayContent(Encoding.UTF8.GetBytes("""{"model":"grok-4.7"}"""));
        zstd.Headers.ContentEncoding.Add("zstd");
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(http, gateway, zstd)).Status);
        var liar = new ByteArrayContent(Encoding.UTF8.GetBytes("""{"model":"grok-4.7"}"""));
        liar.Headers.ContentEncoding.Add("gzip");
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(http, gateway, liar)).Status);
        var twice = Gzip("""{"model":"grok-4.7"}""");
        twice.Headers.ContentEncoding.Add("gzip");
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(http, gateway, twice)).Status);
        Assert.Empty(f.Upstream.Requests);

        var (ok, _) = await PostAsync(http, gateway, Gzip("""{"model":"grok-4.7"}"""));
        Assert.Equal(HttpStatusCode.OK, ok);
        Assert.Single(f.Upstream.Requests);
    }

    [Fact]
    public async Task NoModelField_IsUnchanged_ButABodyThatIsNotJsonIsRefused()
    {
        await using var f = await GrokFixtureAsync();
        await using var gateway = f.StartRun(9);
        using var http = ProxyClient.For(gateway);

        foreach (var body in new[] { "{}", """{"input":"hi","Model":"claude-sonnet-5-5","metadata":{"model":"gpt-5.6"}}""", "[]", "" })
            Assert.Equal(HttpStatusCode.OK, (await PostAsync(http, gateway, Json(body))).Status);
        Assert.Equal(4, f.Upstream.Requests.Count);

        foreach (var body in new[] { "{\"model\":\"claude-sonnet-5-5\"", "model=claude-sonnet-5-5", """{"model":"gpt-5.6",}""", "{\"model\":\"grok-4.7\"} {\"model\":\"gpt-5.6\"}" })
        {
            var (status, answer) = await PostAsync(http, gateway, Json(body));
            Assert.Equal(HttpStatusCode.Forbidden, status);
            Assert.Contains("only Grok models (grok-*) are allowed for this team", answer);
        }
        Assert.Equal(4, f.Upstream.Requests.Count);
    }

    [Fact]
    public async Task OtherModelVhosts_KeepTheirModels()
    {
        await using var f = await GrokFixtureAsync();
        await using var gateway = f.StartRun(10);
        using var http = ProxyClient.For(gateway);

        Assert.Equal(HttpStatusCode.OK, (await PostAsync(http, gateway, Json("""{"model":"claude-sonnet-5-5"}"""), "/v1/messages", vhost: Vhosts.Model)).Status);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(http, gateway, Json("""{"model":"gpt-5.6"}"""), vhost: Vhosts.Xai)).Status);
        Assert.Equal(2, f.Upstream.Requests.Count);
    }

    // ------------------------------------------------------------------ Grok Build 1.0.x asking for its models

    /// <summary>GET /v1/models as the legacy 1.0.x CLI sends it: JSON wanted, and zstd offered beside gzip, deflate and br.</summary>
    private static async Task<(HttpStatusCode Status, string Body)> LegacyListAsync(HttpClient http, RunGateway gateway)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"http://{Vhosts.Grok}/v1/models");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", gateway.Token.Value);
        req.Headers.Accept.ParseAdd("application/json");
        req.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip, deflate, br, zstd");
        req.Headers.TryAddWithoutValidation("User-Agent", "grok/1.0.100");
        req.Headers.TryAddWithoutValidation("x-grok-client-version", "1.0.100");
        using var resp = await http.SendAsync(req, Ct);
        return (resp.StatusCode, await resp.Content.ReadAsStringAsync(Ct));
    }

    /// <summary>The account's list as the Grok upstream names its models: an id and a display name each.</summary>
    private const string NamedList =
        """{"object":"list","data":[{"id":"grok-4.7","name":"Grok 4.7","object":"model"},""" +
        """{"id":"grok-4.7-build-fast","name":"Grok 4.7 Build Fast","object":"model"},""" +
        """{"id":"claude-sonnet-5-5","name":"Claude Sonnet 5.5","object":"model"},{"id":"gpt-5.6","name":"GPT 5.6"}]}""";

    [Theory]
    [InlineData(true, false)]  // the upstream answers zstd when the CLI offers it
    [InlineData(false, true)]  // each model carries a display name
    [InlineData(true, true)]
    public async Task LegacyCli_ModelList_OffersTheAccountsGrokModels_AndKeepsThem(bool zstdWhenOffered, bool displayNames)
    {
        await using var f = await GrokFixtureAsync();
        f.Upstream.V1ModelsZstdWhenAccepted = zstdWhenOffered;
        if (displayNames) f.Upstream.V1ModelsJson = NamedList;
        await using var gateway = f.StartRun(41);
        using var http = ProxyClient.For(gateway);

        var (status, body) = await LegacyListAsync(http, gateway);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(displayNames ? ["grok-4.7", "grok-4.7-build-fast"] : ["grok-4.7", "grok-4.7-build-fast", "GROK-4.6", "grok-4.5"], Ids(body));
        foreach (var other in new[] { "claude", "gpt-", "composer" }) Assert.DoesNotContain(other, body, StringComparison.OrdinalIgnoreCase);
        if (displayNames) Assert.Contains("\"name\":\"Grok 4.7 Build Fast\"", body);

        // Upstream was asked only in encodings the gateway reads; the CLI's other headers went as sent.
        var seen = Assert.Single(f.Upstream.Requests);
        static string[] Codings(string list) => [.. list.Split(',').Select(c => c.Trim())];
        Assert.Equal(["gzip", "deflate", "br"], Codings(seen.Headers["Accept-Encoding"]));
        Assert.Equal(Codings(RunGateway.GrokModelsAcceptEncoding), Codings(seen.Headers["Accept-Encoding"]));
        Assert.Equal("1.0.100", seen.Headers["x-grok-client-version"]);
        Assert.Equal("Bearer " + FakeSecrets.GrokSession1, seen.Authorization);

        // The list the run was answered is what Grok (1.0.x) offers now; Grok (unified) is not listed from it.
        Assert.Equal(displayNames ? ["grok-4.7", "grok-4.7-build-fast"] : ["grok-4.7", "grok-4.7-build-fast", "GROK-4.6", "grok-4.5"],
            f.Host.ModelLists.For(Yawble.Core.Policy.AgentCli.Grok));
        Assert.Null(f.Host.ModelLists.For(Yawble.Core.Policy.AgentCli.GrokUnified));
    }

    [Fact]
    public async Task LegacyCli_ModelList_WithoutTheDefault_IsKeptAsTheUpstreamListsIt()
    {
        await using var f = await GrokFixtureAsync();
        f.Upstream.V1ModelsJson = """{"object":"list","data":[{"id":"grok-4.7","name":"Grok 4.7"},{"id":"grok-4.6","name":"Grok 4.6"},{"id":"claude-sonnet-5-5"}]}""";
        await using var gateway = f.StartRun(42);
        using var http = ProxyClient.For(gateway);

        var (status, body) = await LegacyListAsync(http, gateway);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(["grok-4.7", "grok-4.6"], Ids(body));
        Assert.Equal(["grok-4.7", "grok-4.6"], f.Host.ModelLists.For(Yawble.Core.Policy.AgentCli.Grok));
    }

    [Fact]
    public async Task LegacyCli_ModelList_EmptyOrUnreachable_LeavesTheLastListOffered()
    {
        await using var f = await GrokFixtureAsync();
        await using var gateway = f.StartRun(43);
        using var http = ProxyClient.For(gateway);
        Assert.Equal(HttpStatusCode.OK, (await LegacyListAsync(http, gateway)).Status);
        string[] before = ["grok-4.7", "grok-4.7-build-fast", "GROK-4.6", "grok-4.5"];
        Assert.Equal(before, f.Host.ModelLists.For(Yawble.Core.Policy.AgentCli.Grok));

        // An empty list, or one with no Grok model, is passed on as it is and keeps no list.
        foreach (var empty in new[] { """{"object":"list","data":[]}""", """{"data":[{"id":"claude-sonnet-5-5","name":"Claude"}]}""" })
        {
            f.Upstream.V1ModelsJson = empty;
            var (status, body) = await LegacyListAsync(http, gateway);
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Empty(Ids(body));
            Assert.Equal(before, f.Host.ModelLists.For(Yawble.Core.Policy.AgentCli.Grok));
        }

        // An upstream that drops the connection: 502, logged, and the last list stands.
        f.Upstream.V1ModelsJson = null;
        f.Upstream.V1ModelsAbort = true;
        using var fresh = ProxyClient.For(gateway);
        var (down, answer) = await LegacyListAsync(fresh, gateway);
        Assert.Equal(HttpStatusCode.BadGateway, down);
        Assert.Contains("could not be reached", answer);
        Assert.Contains(f.Log.Read(43), e => e.Kind == GatewayEventKinds.UpstreamError && e.Vhost == Vhosts.Grok && e.Status == 502);
        Assert.Equal(before, f.Host.ModelLists.For(Yawble.Core.Policy.AgentCli.Grok));
    }

    [Theory]
    [InlineData("""{"data":[{"slug":"grok-4.7"},{"model_id":"grok-4.6","display_name":"Grok 4.6"},{"id":"grok-4.5","name":"grok-4.5"}]}""", new[] { "grok-4.7", "grok-4.6", "grok-4.5" })]
    [InlineData("""["grok-4.7","claude-x","grok-4.7"]""", new[] { "grok-4.7" })]
    [InlineData("""{"models":[{"name":"grok-4.5"}],"data":[{"id":"grok-4.7","name":"Grok 4.7"}]}""", new[] { "grok-4.5", "grok-4.7" })]
    [InlineData("""{"data":[{"id":"grok-4.7[fast=true]"}]}""", new string[0])] // not a plain id: not kept for a run's --model
    public void GrokListIds_AreThePlainGrokIdsOffered(string filtered, string[] expected) =>
        Assert.Equal(expected, RunGateway.GrokListIds(Encoding.UTF8.GetBytes(filtered)));

    [Fact]
    public void IsGrokModel_Decisions()
    {
        foreach (var yes in new[] { "grok-4.7", "GROK-4.7", "grok-4.6", "grok-4.5", "grok-4.7-build-fast", "grok-4.7[fast=true]", "grok-code-fast-1" })
            Assert.True(RunGateway.IsGrokModel(yes), yes);
        foreach (var no in new[] { null, "", "grok", "grok-", "grok4.7", "xgrok-4.7", " grok-4.7", "grok-4.7 ", "grok-4.7\t", "grok-4.7\u0000", "claude-grok-4.7", "grok_4.7", "gröк-4.7" })
            Assert.False(RunGateway.IsGrokModel(no), no ?? "<null>");
    }

    [Fact]
    public void DecodeBounded_StopsAtItsLimit()
    {
        var ms = new MemoryStream();
        using (var z = new GZipStream(ms, CompressionLevel.SmallestSize, leaveOpen: true)) z.Write(new byte[64 * 1024]);
        Assert.Equal(64 * 1024, RunGateway.DecodeBounded(ms.ToArray(), "gzip", 64 * 1024).Length);
        Assert.Throws<InvalidDataException>(() => RunGateway.DecodeBounded(ms.ToArray(), "gzip", 64 * 1024 - 1));
        Assert.Throws<NotSupportedException>(() => RunGateway.DecodeBounded([1, 2], "gzip,br", 10));
        // A model request that inflates past the limit is refused, not checked in part.
        var bomb = new MemoryStream();
        using (var z = new GZipStream(bomb, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            z.Write("""{"model":"grok-4.7","pad":" """u8);
            z.Write(Enumerable.Repeat((byte)' ', RunGateway.MaxDecodedBytes).ToArray());
            z.Write("\"}"u8);
        }
        Assert.Contains("could not be read to check its model", RunGateway.GrokModelRefusal(bomb.ToArray(), "gzip") ?? "");
    }
}
