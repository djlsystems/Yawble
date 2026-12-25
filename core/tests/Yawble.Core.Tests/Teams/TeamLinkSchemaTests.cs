using System.Text;
using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Integrations;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The parameter schemas and routes of an API's actions in <c>setup.json</c>: what the product writes comes back whole, and a secret in a spec does not
/// leave the computer, not in the file and not in the plan for the preview. The rows are what <see cref="OpenApiReader"/> makes of a spec.
/// </summary>
public class TeamLinkSchemaTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Token-shaped values, built from parts so that no scanner sees a whole one.
    private static readonly string Planted = "s" + "k-" + string.Concat(Enumerable.Repeat("Zq7", 10));
    private static readonly string Sid = "A" + "C" + string.Concat(Enumerable.Repeat("1a", 16));
    private static readonly string Bot = "123456789" + ":" + string.Concat(Enumerable.Repeat("Ab3d", 8));

    private const string Everything = """
        {"openapi":"3.0.0","info":{"title":"Shop"},"servers":[{"url":"https://shop.example"}],
         "paths":{
          "/2010-04-01/Accounts/{AccountSid}/Messages/{Token}.json":{
            "parameters":[{"name":"AccountSid","in":"path","required":true,"schema":{"type":"string","minLength":34,"maxLength":34,"pattern":"^AC[0-9a-fA-F]{32}$"}}],
            "post":{"operationId":"CreateMessageForAccountByAccountSidV2010","summary":"Send","parameters":[
              {"name":"Token","in":"path","required":true,"description":"The message","schema":{"type":"string"}},
              {"name":"X-Api-Key","in":"header","schema":{"type":"string","format":"password","nullable":true}},
              {"name":"body","in":"query","schema":{"type":"string"}},
              {"name":"sortKey","in":"query","schema":{"type":"string","enum":["name","date"]}},
              {"name":"limit","in":"query","schema":{"type":"integer","format":"int32","minimum":1,"maximum":100,"default":20,"example":50,"exclusiveMaximum":true}},
              {"name":"ids","in":"query","schema":{"type":"array","items":{"type":"integer","multipleOf":2},"uniqueItems":true,"minItems":1,"maxItems":9}}],
             "requestBody":{"required":true,"content":{"application/json":{"schema":{"$ref":"#/components/schemas/Message"}}}}}},
          "/repos/{owner}/{repo}/hooks/{hook_id}/deliveries":{"get":{"responses":{}}},
          "/providers/Microsoft.Compute/virtualMachines/2024-01-01-preview":{"get":{"responses":{}}},
          "/tokens/oauth2/{token}":{"delete":{"responses":{}}},
          "/upload":{"put":{"operationId":"upload","requestBody":{"content":{"multipart/form-data":{"schema":{"type":"object","properties":{"file":{"type":"string","format":"binary"},"note":{"type":"string","default":"none"}},"required":["file"]}}}}}}},
         "components":{"schemas":{
          "Message":{"type":"object","title":"A message","description":"What is sent. See https://docs.example/messages#send","required":["to","default"],"additionalProperties":{"type":"string"},
            "minProperties":1,"maxProperties":20,"example":{"to":"+15550100","tags":["a","b"]},
            "properties":{
              "to":{"type":"string","description":"The number","readOnly":false},
              "default":{"type":"boolean","default":true,"deprecated":true},
              "example":{"type":["string","null"],"examples":["one","two"],"const":"one"},
              "properties":{"type":"object","additionalProperties":false,"patternProperties":{"^x-":{"type":"number"}}},
              "kind":{"oneOf":[{"type":"string"},{"$ref":"#/components/schemas/Node"}],"discriminator":{"propertyName":"kind","mapping":{"node":"#/components/schemas/Node"}}},
              "all":{"allOf":[{"type":"object"},{"anyOf":[{"type":"string","x-unit":"km"}]}],"not":{"type":"null"}},
              "pair":{"type":"array","prefixItems":[{"type":"string"},{"type":"integer"}],"items":false},
              "xml":{"type":"string","xml":{"name":"x","attribute":true},"externalDocs":{"url":"https://docs.example/xml"}}}},
          "Node":{"type":"object","properties":{"next":{"$ref":"#/components/schemas/Node"}}}}}}
        """;

    private const string Everything2 = """
        {"swagger":"2.0","info":{"title":"Old"},"host":"old.example","paths":{
          "/things/{id}":{"put":{"operationId":"putThing","parameters":[
            {"name":"id","in":"path","required":true,"type":"integer","format":"int64"},
            {"name":"tags","in":"query","type":"array","items":{"type":"string","enum":["red","blue"]},"default":["red"]},
            {"name":"thing","in":"body","required":true,"schema":{"type":"object","properties":{"id":{"type":"integer"}}}}]}},
          "/form":{"post":{"operationId":"postForm","parameters":[
            {"name":"title","in":"formData","description":"The title","required":true,"type":"string","minLength":1,"maxLength":80,"pattern":"^[A-Z]"},
            {"name":"count","in":"formData","type":"integer","minimum":0,"maximum":5,"default":1}]}}}}
        """;

    // What Discover writes for a website, one action with parameters and one without.
    private const string WebsiteFill = """{"type":"object","properties":{"selector":{"type":"string","description":"CSS selector of the field"},"text":{"type":"string","description":"What to type"}},"required":["selector","text"]}""";

    private static void Row(MoveRig r, long api, string path, string method, string route, JsonObject schema) =>
        r.Source("INSERT INTO api_commands (api_id, path, summary, method, route, params, class, class_source, class_reason, first_seen_at, last_seen_at) VALUES ($a, $p, 's', $m, $r, $x, 'change', 'method', 'r', '2026-01-01', '2026-01-01')",
            ("$a", api), ("$p", path), ("$m", method), ("$r", route), ("$x", schema.ToJsonString()));

    private static IReadOnlyList<ApiAction> Seed(MoveRig r, long api, string spec)
    {
        var actions = OpenApiReader.Read(spec, null).Actions;
        foreach (var a in actions) Row(r, api, a.Id, a.Method, a.Route, a.Params);
        return actions;
    }

    private static (string Text, SetupData Data) Collect(MoveRig r)
    {
        using var c = Yawble.Core.Storage.Db.Open(r.SourceDb.ConnectionString);
        var bytes = TeamLinkSetup.Collect(c, r.SourceTeam).Bytes;
        return (Encoding.UTF8.GetString(bytes), TeamLinkSetup.Read(bytes));
    }

    [Fact]
    public async Task EveryShapeTheProductWrites_ComesBackWhole_WithItsIdAndRoute()
    {
        await using var r = await MoveRig.Start(Ct);
        var seeded = Seed(r, r.SrcApi("Shop", "https://shop.example"), Everything);
        var old = Seed(r, r.SrcApi("Old", "https://old.example"), Everything2);
        Assert.Equal((5, 2), (seeded.Count, old.Count));
        var site = r.SrcApi("Portal", "https://portal.example", kind: "website");
        Row(r, site, "fill", "BROWSER", "fill", JsonNode.Parse(WebsiteFill)!.AsObject());
        Row(r, site, "screenshot", "BROWSER", "screenshot", new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() });

        var data = Collect(r).Data;
        foreach (var (name, actions) in new[] { ("Shop", seeded), ("Old", old) })
        {
            var entry = data.Entries.Single(e => e.Name == name);
            Assert.DoesNotContain("label", entry.Hidden);
            Assert.Equal(actions.Select(a => (a.Id, a.Method, a.Route)).Order(), entry.Actions.Select(a => (a.Path, a.Method, a.Route)).Order());
            foreach (var a in actions)
            {
                var got = entry.Actions.Single(x => x.Path == a.Id).Params;
                Assert.True(JsonNode.DeepEquals(a.Params, got), $"{a.Id}\nwas {a.Params.ToJsonString()}\nis  {got.ToJsonString()}");
            }
        }
        var fill = data.Entries.Single(e => e.Name == "Portal").Actions.Single(a => a.Path == "fill").Params;
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(WebsiteFill), fill), fill.ToJsonString());
    }

    public static TheoryData<string> Kinds => ["key", "sid", "bot"];

    private static string Of(string kind) => kind switch { "key" => Planted, "sid" => Sid, _ => Bot };

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task ASecretInASchema_IsInNeitherTheFileNorThePlan_AndOnlyItsValueIsDropped(string kind)
    {
        var secret = Of(kind);
        await using var r = await MoveRig.Start(Ct);
        var api = r.SrcApi("Leaky", "https://leaky.example");
        // Left out on purpose: default, example, examples, const, a whole enum and any other value that holds it. Replaced: the word in a description or title.
        JsonObject Leaf() => new()
        {
            ["type"] = "string", ["x-in"] = "query", ["x-name"] = "a", ["minLength"] = 3, ["title"] = $"Use {secret}", ["description"] = $"Send {secret} here (in query)", ["default"] = secret, ["example"] = $"id {secret}",
            ["examples"] = new JsonObject { ["one"] = new JsonObject { ["value"] = secret } }, ["const"] = secret, ["enum"] = new JsonArray("plain", secret), ["x-example"] = new JsonArray(new JsonObject { ["deep"] = secret }),
            ["pattern"] = $"^{secret}$",
        };
        var schema = new JsonObject
        {
            ["type"] = "object", ["x-body"] = "json", ["required"] = new JsonArray("a"),
            ["properties"] = new JsonObject
            {
                ["a"] = Leaf(),
                ["body"] = new JsonObject
                {
                    ["type"] = "array", ["items"] = Leaf(), ["allOf"] = new JsonArray(Leaf()), ["additionalProperties"] = Leaf(), ["prefixItems"] = new JsonArray(Leaf(), secret), ["not"] = secret,
                    ["example"] = new JsonObject { [secret] = 1 }, [secret] = true,
                },
            },
        };
        Row(r, api, "leak", "GET", "/leak", schema);

        var (text, data) = Collect(r);
        Assert.DoesNotContain(secret, text);
        using (var c = Yawble.Core.Storage.Db.Open(r.SourceDb.ConnectionString))
        {
            var half = TeamLinkCreate.SourceHalf(data, TeamLinks.Collect(c, r.SourceTeam));
            Assert.NotNull(half.Plan);
            Assert.DoesNotContain(secret, half.Plan!.ToJsonString());
            Assert.DoesNotContain(secret, half.EntriesJson().ToJsonString());
        }

        JsonObject Clean() => new()
        {
            ["type"] = "string", ["x-in"] = "query", ["x-name"] = "a", ["minLength"] = 3, ["title"] = $"Use {TeamLinkClean.Hidden}", ["description"] = $"Send {TeamLinkClean.Hidden} here (in query)",
        };
        var expected = new JsonObject
        {
            ["type"] = "object", ["x-body"] = "json", ["required"] = new JsonArray("a"),
            ["properties"] = new JsonObject
            {
                ["a"] = Clean(),
                ["body"] = new JsonObject { ["type"] = "array", ["items"] = Clean(), ["allOf"] = new JsonArray(Clean()), ["additionalProperties"] = Clean(), ["prefixItems"] = new JsonArray(Clean()) },
            },
        };
        var entry = Assert.Single(data.Entries);
        Assert.Contains("label", entry.Hidden);
        var got = Assert.Single(entry.Actions).Params;
        Assert.True(JsonNode.DeepEquals(expected, got), got.ToJsonString());
    }

    [Fact]
    public async Task AValueUnderANameOfASecret_IsLeftOutWhateverItLooksLike_WhileItsShapeStays()
    {
        await using var r = await MoveRig.Start(Ct);
        var api = r.SrcApi("Named", "https://named.example");
        Row(r, api, "login", "POST", "/login", JsonNode.Parse("""
            {"type":"object","properties":{
              "password":{"type":"string","format":"password","minLength":8,"pattern":"^[a-z0-9]+$","default":"hunter2","example":"hunter3"},
              "pin":{"type":"integer","x-in":"header","x-name":"X-Auth-Token","default":481516},
              "one_token":{"type":"string","enum":["hunter4"]},
              "token_type":{"type":"string","enum":["bearer","basic"]},
              "auth":{"type":"object","properties":{"value":{"type":"string","example":"hunter5"}}},
              "body":{"type":"object","example":{"user":"ada","password":"hunter6"}},
              "user":{"type":"string","default":"ada","description":"password=hunter7 works"}}}
            """)!.AsObject());

        var (text, data) = Collect(r);
        Assert.DoesNotContain("hunter", text);
        Assert.DoesNotContain("481516", text);
        var got = Assert.Single(Assert.Single(data.Entries).Actions).Params;
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""
            {"type":"object","properties":{
              "password":{"type":"string","format":"password","minLength":8,"pattern":"^[a-z0-9]+$"},
              "pin":{"type":"integer","x-in":"header","x-name":"X-Auth-Token"},
              "one_token":{"type":"string"},
              "token_type":{"type":"string","enum":["bearer","basic"]},
              "auth":{"type":"object","properties":{"value":{"type":"string"}}},
              "body":{"type":"object"},
              "user":{"type":"string","default":"ada","description":"password=[hidden] works"}}}
            """), got), got.ToJsonString());
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task ASecretInARouteAnIdOrAParameterName_LeavesThatActionOut_AndTheOthersStay(string kind)
    {
        var secret = Of(kind);
        await using var r = await MoveRig.Start(Ct);
        var api = r.SrcApi("Routes", "https://routes.example");
        var plain = JsonNode.Parse("""{"type":"object","properties":{}}""")!.AsObject();
        Row(r, api, "ok", "GET", "/ok/{id}", plain);
        Row(r, api, "inRoute", "GET", $"/x/{secret}/send", plain);
        Row(r, api, "inQuery", "GET", $"/x?version={secret}", plain);
        Row(r, api, "encoded", "GET", "/x/" + string.Concat(secret.Select(ch => "%" + ((int)ch).ToString("X2"))), plain);
        Row(r, api, $"GET /y/{secret}", "GET", "/y", plain);
        Row(r, api, "inName", "GET", "/n", new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { [secret] = new JsonObject { ["type"] = "string" } } });
        Row(r, api, "inWire", "GET", "/w", new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["a"] = new JsonObject { ["x-name"] = secret } } });
        Row(r, api, "inRequired", "GET", "/r", new JsonObject { ["type"] = "object", ["required"] = new JsonArray(secret) });

        var (text, data) = Collect(r);
        Assert.DoesNotContain(secret, text);
        Assert.DoesNotContain("%" + ((int)secret[0]).ToString("X2"), text);
        var entry = Assert.Single(data.Entries);
        Assert.Null(entry.NotCreated);
        Assert.Equal("ok", Assert.Single(entry.Actions).Path);
        Assert.Contains("label", entry.Hidden);
    }

    [Theory]
    [InlineData("/hooks/T0123ABCD/B0123ABCD/x", true)]
    [InlineData("/token/abc123def456/use", true)]
    [InlineData("/x?api_key=abc", true)]
    [InlineData("/x?api_key={key}", false)]
    [InlineData("/x?action=list", false)]
    [InlineData("/repos/{owner}/{repo}/hooks/{hook_id}/deliveries", false)]
    [InlineData("/secret-scanning/alerts/{alert_number}/locations", false)]
    [InlineData("/password/reset", false)]
    [InlineData("ListAccountsByAccountIdV2TransactionsV1", false)]
    [InlineData("getV1Users2FaOauth2Settings", false)]
    [InlineData("virtualMachines_CreateOrUpdate_2024-01-01-preview", false)]
    public void ARouteOrId_IsTakenForASecretByItsShape_NotForItsLength(string name, bool holds) =>
        Assert.Equal(holds, new TeamLinkSchema().NameHoldsSecret(name));
}
