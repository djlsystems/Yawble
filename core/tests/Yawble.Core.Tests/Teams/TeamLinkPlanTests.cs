using System.Text;
using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The preview's two halves: the source's (entries for the page, and the plan) and the target's (the plan's text to what this computer would do),
/// and the wire's <c>links</c>. The text between them crosses the cloud, so it holds only what the target needs and is read defensively.
/// </summary>
public class TeamLinkPlanTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string FieldValue = "FIELD-VALUE-MARKER-71", EnvValue = "ENV-VALUE-MARKER-72", RulePattern = "RULE-PATTERN-MARKER-73", NoteText = "NOTE-MARKER-74", NeededBy = "NEEDED-BY-MARKER-75";

    private static async Task<MoveRig> Package()
    {
        var r = await MoveRig.Start(Ct);
        var twilio = r.SrcConn("Twilio", "secret", MoveRig.FieldsJson(("region", false, FieldValue), ("token", true, null)));
        var api = r.SrcApi("Twilio", "https://api.twilio.com", twilio);
        r.SrcAction(api, "GET /Messages", route: "/Messages");
        var gmail = r.SrcConn("Gmail", "email", MoveRig.MailFields());
        r.SrcMailbox("Gmail", gmail);
        r.SrcMcp("files", "npx", "[\"-y\",\"x\"]", env: $"[{{\"name\":\"API_KEY\",\"secret\":true}},{{\"name\":\"PLAIN\",\"value\":\"{EnvValue}\",\"secret\":false}}]");
        r.SrcCli("gh");
        return r;
    }

    private static LinkCreateRequest WithRules(LinkCreateRequest req) => req with
    {
        Setup = new SetupData([.. req.Setup.Entries.Select(e => e with
        {
            Rules = [new SetupRule(RulePattern, "allow"), new SetupRule("deny " + RulePattern, "deny")], Note = NoteText,
        })], req.Setup.Skipped),
        Links = [.. req.Links.Select(l => l with { NeededBy = [NeededBy], Rules = [RulePattern], Note = NoteText })],
    };

    // ---- the source's half

    [Fact]
    public async Task TheSourceHalf_AnswersTheEntriesForThePage_WithAuthWhereAndAllowed_AndAConnectionFoldedIntoItsIntegration()
    {
        await using var r = await Package();
        var half = TeamLinkCreate.SourceHalf(WithRules(r.Request()).Setup, r.Request().Links);

        Assert.DoesNotContain(half.Entries, e => e.Kind == TeamLinks.Connection);   // both Connections are used by an integration
        var api = Assert.Single(half.Entries, e => e.Kind == TeamLinks.Api);
        Assert.Equal(("Twilio", "password", "https://api.twilio.com", false, 1), (api.Connection, api.Auth, api.Where, api.WhereCut, api.Allowed));
        Assert.Equal("Twilio", api.Name);
        var mail = Assert.Single(half.Entries, e => e.Kind == TeamLinks.Email);
        Assert.Equal(("Gmail", "password", "me@example.com"), (mail.Connection, mail.Auth, mail.Where));
        var files = Assert.Single(half.Entries, e => e.Kind == TeamLinks.Mcp);
        Assert.Equal(("password", "npx -y x"), (files.Auth, files.Where));
        var json = half.EntriesJson()[0]!.AsObject();
        Assert.True(json.ContainsKey("whereCut"));
        Assert.NotNull(half.Plan);
    }

    [Fact]
    public async Task TheSourceHalf_RunsTheChecksOfTheEntry_AnEntryThatCannotBeMadeIsInThePlanWithItsWhy()
    {
        await using var r = await Package();
        var req = r.Request();
        var setup = new SetupData([.. req.Setup.Entries.Select(e => e.Name switch
        {
            "files" => e with { Command = "" },
            "gh" => e with { NotCreated = "no way" },
            _ => e,
        })], [new SetupSkipped("Old CRM", "more than 200 entries", TeamLinks.Api)]);
        var half = TeamLinkCreate.SourceHalf(setup, req.Links);

        var plan = half.Plan!;
        Assert.Contains(plan, n => n!["name"]!.GetValue<string>() == "files" && n["createWhy"] is not null);
        Assert.Contains(plan, n => n!["name"]!.GetValue<string>() == "gh" && n["notCreated"]!.GetValue<string>() == "no way");
        Assert.Contains(plan, n => n!["name"]!.GetValue<string>() == "Old CRM" && n["type"]!.GetValue<string>() == "api" && n["key"]!.GetValue<string>() == "");
    }

    [Fact]
    public async Task ThePlan_HoldsNoValueOfAVariableOrField_NoRule_NoNote_NoNeededBy()
    {
        await using var r = await Package();
        var req = WithRules(r.Request());
        var half = TeamLinkCreate.SourceHalf(req.Setup, req.Links);

        var text = half.Plan!.ToJsonString() + half.EntriesJson().ToJsonString();
        foreach (var marker in new[] { FieldValue, EnvValue, RulePattern, NoteText, NeededBy, "Messages" })
            Assert.DoesNotContain(marker, text, StringComparison.Ordinal);
        Assert.Contains("api.twilio.com", text, StringComparison.Ordinal);   // what the target needs is there
        // and the target still reaches the same lists from it
        var viaText = r.Create.PreviewFromPlan(half.Plan!.ToJsonString());
        Assert.NotNull(viaText);
        Assert.Equal(r.Create.Preview(req).Create, viaText!.Create);
    }

    [Fact]
    public async Task ThePlan_IsLeftOut_OverFiveHundredItemsOrOverTheBytes()
    {
        await using var r = await MoveRig.Start(Ct);
        var req = r.Request();
        var one = new SetupEntry("cli:1", TeamLinks.Cli, "a", null);
        var many = Enumerable.Range(0, 3).Select(i => one with { Key = "cli:" + i, Name = "tool" + i }).ToList();
        Assert.NotNull(TeamLinkCreate.SourceHalf(new SetupData(many, []), req.Links).Plan);

        var skipped = Enumerable.Range(0, 501).Select(i => new SetupSkipped("s" + i, "why")).ToList();
        Assert.Null(TeamLinkCreate.SourceHalf(new SetupData([], skipped), req.Links).Plan);

        var longWhere = string.Concat(Enumerable.Repeat("https://example.com/", 1));
        var heavy = Enumerable.Range(0, 200).Select(i => new SetupEntry("api:" + i, TeamLinks.Api, "x" + i, null)
        {
            BaseUrl = longWhere,
            Auth = new JsonObject(),
        }).ToList();
        var links = heavy.Select(h => new LinkEntryData(h.Key, TeamLinks.Api, h.Name, new LinkService(Address: "https://example.com/" + new string('a', 290)), null,
            [.. Enumerable.Range(0, 50).Select(f => new LinkField("k" + f, new string('l', 70), false))], [], null, [], "", [], [])).ToList();
        var big = TeamLinkCreate.SourceHalf(new SetupData(heavy, []), links);
        Assert.True(big.Plan is null || Encoding.UTF8.GetByteCount(big.Plan.ToJsonString()) <= TeamLinkCreate.MaxPlanBytes);
        Assert.Null(big.Plan);   // 200 entries of about 5 KB each
        Assert.Equal(200, big.Entries.Count);
    }

    // ---- the target's half

    [Fact]
    public async Task TheTwoHalvesOneAfterTheOther_EqualApply_ThroughTheText()
    {
        await using var r = await Package();
        var req = r.Request();
        var half = TeamLinkCreate.SourceHalf(req.Setup, req.Links);
        var preview = r.Create.PreviewFromPlan(half.Plan!.ToJsonString())!;
        var result = r.Create.Apply(req);

        string Here(LinkPreviewEntry p) => p.As ?? p.Name;
        Assert.Equal(result.Created.Select(m => (m.Key, m.Type, m.Name)).Order(), preview.Entries.Where(p => p.State == LinkPreviewState.Create).Select(p => (p.Key, p.Type, Here(p))).Order());
        Assert.Equal(result.Reused.Select(m => (m.Key, m.Type, m.Name)).Order(), preview.Entries.Where(p => p.State == LinkPreviewState.Reuse).Select(p => (p.Key, p.Type, Here(p))).Order());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json")]
    [InlineData("{\"a\":1}")]
    [InlineData("\"text\"")]
    [InlineData("[1, \"two\", null, [], true]")]
    public async Task ATextThatIsNoPlan_NeverThrows_AndAnswersNullOrAnEmptyPreview(string? text)
    {
        await using var r = await MoveRig.Start(Ct);
        var preview = r.Create.PreviewFromPlan(text);
        if (preview is not null) Assert.Empty(preview.Entries);
    }

    [Fact]
    public async Task ABadItem_IsLeftOut_ARepeatedKeyCountsOnce_AndAKeyOfAnotherKindReadsAsMissing()
    {
        await using var r = await MoveRig.Start(Ct);
        var text = """
            [
              {"key":"api:1","type":"api","name":"Good","auth":"none","where":""},
              {"key":"api:1","type":"api","name":"Again","auth":"none"},
              {"key":"api:2","key":"api:3","type":"api","name":"Twice","auth":"none"},
              {"key":["x"],"type":"api","name":"Bad key"},
              {"key":"api:4","type":"spaceship","name":"Bad type"},
              {"key":"api:5","type":"api","name":7},
              {"key":"api:6","type":"api","name":"Odd","auth":5,"where":{"a":1},"notCreated":[],"match":"text","cli":false,"connection":3,"connectionKind":{}},
              {"key":"api:7","type":"api","name":"Matched","match":{"service":{"address":"https://m.example.com","address":"https://other.example.com","args":"no"},"fields":[1,{"key":"k","secret":"yes"}],"hidden":{"a":1}}}
            ]
            """;

        var preview = r.Create.PreviewFromPlan(text);

        Assert.NotNull(preview);
        var names = preview!.Entries.Select(e => e.Name).ToList();
        Assert.Contains("Good", names);
        Assert.DoesNotContain("Again", names);
        Assert.Contains("Twice", names);
        Assert.DoesNotContain("Bad key", names);
        Assert.DoesNotContain("Bad type", names);
        Assert.DoesNotContain(names, n => n.Length == 0);
        Assert.Contains("Odd", names);
        Assert.Contains("Matched", names);
        Assert.All(preview.Entries.Where(e => e.Name is "Odd" or "Matched"), e => Assert.Equal(LinkPreviewState.Create, e.State));
    }

    [Fact]
    public async Task EveryTextOfThePlan_IsCleanedAgain_AtTheTarget()
    {
        await using var r = await MoveRig.Start(Ct);
        var secretUrl = "https://user:pa55w0rd-MARKER@host.example.com/path?token=abcdef0123456789abcdef0123456789";
        var text = new JsonArray(new JsonObject
        {
            ["key"] = "api:1", ["type"] = "api", ["name"] = "Name\u202Eevil", ["auth"] = "password", ["where"] = secretUrl, ["notCreated"] = null,
        }, new JsonObject { ["key"] = "api:2", ["type"] = "api", ["name"] = "Long " + new string('n', 300), ["notCreated"] = "why " + new string('w', 3000) }).ToJsonString();

        var preview = r.Create.PreviewFromPlan(text)!;
        var wire = LinkPreviewWire.ToJson(preview).ToJsonString();

        Assert.DoesNotContain("pa55w0rd-MARKER", wire, StringComparison.Ordinal);
        Assert.DoesNotContain("abcdef0123456789abcdef0123456789", wire, StringComparison.Ordinal);
        Assert.DoesNotContain("\u202E", wire, StringComparison.Ordinal);
        Assert.All(preview.Entries, e => Assert.True(e.Name.Length <= TeamLinkCreate.MaxWireName));
    }

    [Fact]
    public async Task AConnectionThatIsReusedOrNotCreated_GivesItsIntegrationNoSignInToType()
    {
        await using var r = await MoveRig.Start(Ct);
        var twilio = r.SrcConn("Twilio", "secret", MoveRig.FieldsJson(("token", true, null)));
        r.SrcApi("Twilio", "https://api.twilio.com", twilio);
        var req = r.Request();
        var half = TeamLinkCreate.SourceHalf(req.Setup, req.Links);

        var made = r.Create.PreviewFromPlan(half.Plan!.ToJsonString())!;
        Assert.Contains(made.NeedSecret, i => i.Name == "Twilio" && i.Kind == TeamLinks.Api);   // the move makes the Connection: the API needs its token

        // the Connection cannot be made (hidden characters in its package): the API gets none
        var broken = req with { Setup = new SetupData([.. req.Setup.Entries.Select(e => e.Type == TeamLinks.Connection ? e with { NotCreated = "no" } : e)], []) };
        var notMade = r.Create.PreviewFromPlan(TeamLinkCreate.SourceHalf(broken.Setup, broken.Links).Plan!.ToJsonString())!;
        Assert.DoesNotContain(notMade.NeedSecret, i => i.Kind == TeamLinks.Api);
        Assert.Contains(notMade.Entries, e => e.Type == TeamLinks.Connection && e.State == LinkPreviewState.NotCreated);

        // the Connection is here already, the same one: reused, never written
        MoveRig.Sql(r.TargetDb, $"INSERT INTO connections (name, store_key, kind, fields, created_at, updated_at) VALUES ('Twilio', 'k', 'secret', '[{{\"key\":\"token\",\"label\":\"token\",\"secret\":true}}]', {MoveRig.At})");
        var reused = r.Create.PreviewFromPlan(half.Plan!.ToJsonString())!;
        Assert.Equal(r.Create.Preview(req).NeedSecret, reused.NeedSecret);
    }

    // ---- the wire

    [Fact]
    public async Task TheWireLinks_HasTheSixLists_WithTheLimits()
    {
        await using var r = await Package();
        var req = r.Request();
        var preview = r.Create.Preview(req);
        var wire = LinkPreviewWire.ToJson(preview);
        Assert.Equal(["create", "reuse", "needSecret", "off", "notCreated", "renamed"], wire.Select(p => p.Key));
        Assert.Equal("api", wire["create"]!.AsArray().Select(n => n!["kind"]!.GetValue<string>()).First(k => k == "api"));
        var need = wire["needSecret"]!.AsArray().First(n => n!["kind"]!.GetValue<string>() == "api")!.AsObject();
        Assert.Equal("https://api.twilio.com", need["where"]!.GetValue<string>());
        Assert.False(need["whereCut"]!.GetValue<bool>());

        var many = new LinkPreview([], [.. Enumerable.Range(0, 250).Select(i => new LinkPreviewItem(new string('n', 150), "api"))], [], 
            [new LinkPreviewItem("x", "mcp", new string('w', 400))], [], [new LinkPreviewItem("y", "api", Why: new string('y', 400))], [new LinkPreviewItem("z", "api", As: "q")]);
        var limited = LinkPreviewWire.ToJson(many);
        Assert.Equal(200, limited["create"]!.AsArray().Count);
        Assert.Equal(100, limited["create"]![0]!["name"]!.GetValue<string>().Length);
        var where = limited["needSecret"]![0]!;
        Assert.Equal((300, true), (where["where"]!.GetValue<string>().Length, where["whereCut"]!.GetValue<bool>()));
        Assert.Equal(300, limited["notCreated"]![0]!["why"]!.GetValue<string>().Length);
        Assert.Equal("q", limited["renamed"]![0]!["as"]!.GetValue<string>());
    }

    // ---- a text the cloud sent that parses but cannot be read

    private const string LoneSurrogate = "\\ud800";

    [Theory]
    [InlineData("[{\"key\":\"cli:1\",\"type\":\"cli\",\"name\":\"" + LoneSurrogate + "\"},{\"key\":\"cli:2\",\"type\":\"cli\",\"name\":\"fine\"}]")]
    [InlineData("[{\"key\":\"cli:1\",\"type\":\"cli\",\"name\":\"ok\",\"" + LoneSurrogate + "\":1},{\"key\":\"cli:2\",\"type\":\"cli\",\"name\":\"fine\"}]")]
    [InlineData("[{\"key\":\"cli:1\",\"type\":\"cli\",\"name\":\"ok\",\"match\":{\"service\":{\"command\":\"" + LoneSurrogate + "\"}}},{\"key\":\"cli:2\",\"type\":\"cli\",\"name\":\"fine\"}]")]
    [InlineData("[{\"key\":\"cli:1\",\"type\":\"cli\",\"name\":\"ok\",\"match\":{\"" + LoneSurrogate + "\":{}}},{\"key\":\"cli:2\",\"type\":\"cli\",\"name\":\"fine\"}]")]
    public async Task APlanText_WithALoneSurrogate_LeavesOutThatItem_AndKeepsTheOthers_AndNeverThrows(string text)
    {
        await using var r = await MoveRig.Start(Ct);
        var preview = r.Create.PreviewFromPlan(text);
        Assert.NotNull(preview);
        Assert.Equal(["fine"], preview.Entries.Select(e => e.Name));
    }

    [Fact]
    public async Task TheSourceHalf_ListsTheEntriesTheFileLeftOut_Last_WithNoAuthAndNoAddress_WithinTheSame200()
    {
        await using var r = await MoveRig.Start(Ct);
        var one = new SetupEntry("cli:1", TeamLinks.Cli, "gh", null);
        var half = TeamLinkCreate.SourceHalf(new SetupData([one], [new SetupSkipped("Big", "too big"), new SetupSkipped("Odd", "odd")]), []);
        Assert.Equal(["gh", "Big", "Odd"], half.Entries.Select(e => e.Name));
        Assert.All(half.Entries.Skip(1), e => Assert.Equal(("none", ""), (e.Auth, e.Where)));

        var many = Enumerable.Range(0, 199).Select(i => one with { Key = "cli:" + i, Name = "tool" + i }).ToList();
        var full = TeamLinkCreate.SourceHalf(new SetupData(many, [new SetupSkipped("Big", "a"), new SetupSkipped("Odd", "b")]), []);
        Assert.Equal(200, full.Entries.Count);
        Assert.Equal("Big", full.Entries[^1].Name);
    }}
