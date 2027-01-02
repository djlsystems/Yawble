using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The guided setup's half of a file's entry: the optional <c>setup</c> in the file, cleaned on write and on read, and the <c>setup</c> of an
/// ImportLink. Pure: entries in, JSON out.
/// </summary>
public class TeamLinkGuideTests
{
    private static LinkEntryData Entry(string type, LinkService service, string name = "Thing", string? account = null, IReadOnlyList<LinkField>? fields = null,
        string? connection = null, string note = "", string[]? hidden = null, LinkFileSetup? setup = null, string key = "") =>
        new(key.Length > 0 ? key : type + ":1", type, name, service, account, fields ?? [], [], connection, ["the team"], note, hidden ?? [], [])
        { Setup = setup is null ? null : TeamLinkGuide.Clean(type, service, setup) };

    /// <summary>The entries as the reader of a file gets them.</summary>
    private static IReadOnlyList<LinkEntryData> Reread(params LinkEntryData[] entries) => TeamLinkMatch.Parse(JsonNode.Parse(TeamLinks.ToFileJson(entries).ToJsonString()), out _);

    private static LinkEntryData FromFile(string type, string service, string setup) => TeamLinkMatch.Parse(new JsonArray(JsonNode.Parse(
        $$"""{ "key": "{{type}}:1", "type": "{{type}}", "name": "Thing", "service": {{service}}, "setup": {{setup}} }""")), out _).Single();

    private static JsonObject Setup(LinkEntryData e, LinkEntryData? uses = null) => TeamLinkGuide.ToJson(e, uses);

    private static string? Text(JsonObject o, string key) => o[key]?.GetValue<string>();

    private static string[] Hidden(JsonObject o) => [.. o["hidden"]!.AsArray().Select(h => h!.GetValue<string>())];

    private static readonly LinkService Web = new(Address: "https://api.example.com/v1");

    // ---- in the file

    [Fact]
    public void EveryField_IsTheSameAfterWriteAndRead()
    {
        var read = Reread(
            Entry("connection", new LinkService(), setup: new LinkFileSetup(ConnectionKind: "oauth")),
            Entry("api", Web, setup: new LinkFileSetup(DocsUrl: "https://docs.example.com/start?lang=en", AuthType: "header", AuthName: "X-Api-Key")),
            Entry("mcp", Web, setup: new LinkFileSetup(AuthType: "header", AuthName: "X-Search")));
        Assert.Equal(new LinkFileSetup(ConnectionKind: "oauth"), read[0].Setup);
        Assert.Equal(new LinkFileSetup(DocsUrl: "https://docs.example.com/start?lang=en", AuthType: "header", AuthName: "X-Api-Key"), read[1].Setup);
        Assert.Equal(new LinkFileSetup(AuthType: "header", AuthName: "X-Search"), read[2].Setup);
    }

    [Theory]
    [InlineData("connection", "secret")]
    [InlineData("connection", "oauth")]
    [InlineData("connection", "website")]
    [InlineData("connection", "email")]
    [InlineData("api", "bearer")]
    [InlineData("api", "header")]
    [InlineData("api", "query")]
    [InlineData("api", "basic")]
    [InlineData("api", "oauth2")]
    [InlineData("mcp", "none")]
    [InlineData("mcp", "bearer")]
    [InlineData("mcp", "header")]
    [InlineData("mcp", "oauth")]
    public void EveryKnownValue_IsKept(string type, string value)
    {
        var setup = Reread(Entry(type, type == "connection" ? new LinkService() : Web, setup: new LinkFileSetup(ConnectionKind: value, AuthType: value)))[0].Setup!;
        Assert.Equal(value, type == "connection" ? setup.ConnectionKind : setup.AuthType);
    }

    [Theory]
    [InlineData("connection", "{}", """{ "kind": "passkey" }""")]
    [InlineData("connection", "{}", """{ "kind": 5 }""")]
    [InlineData("connection", "{}", """{ "authType": "bearer" }""")]
    [InlineData("api", """{ "address": "https://api.example.com" }""", """{ "authType": "oauth", "authName": "X-Key" }""")]
    [InlineData("api", """{ "address": "https://api.example.com" }""", """{ "docsUrl": "javascript:alert(1)" }""")]
    [InlineData("api", """{ "address": "https://api.example.com" }""", """{ "docsUrl": "file:///c:/x" }""")]
    [InlineData("mcp", """{ "address": "https://api.example.com" }""", """{ "authType": "query" }""")]
    [InlineData("mcp", """{ "command": "npx" }""", """{ "authType": "bearer" }""")]
    [InlineData("cli", """{ "command": "gh" }""", """{ "authType": "bearer" }""")]
    [InlineData("website", """{ "address": "https://api.example.com" }""", """{ "kind": "website" }""")]
    [InlineData("api", """{ "address": "https://api.example.com" }""", "\"text\"")]
    [InlineData("api", """{ "address": "https://api.example.com" }""", "null")]
    public void AnUnknownValue_OrOneOfAnotherType_IsAbsent(string type, string service, string setup) => Assert.Null(FromFile(type, service, setup).Setup);

    [Fact]
    public void AFileWithoutSetup_HasNone_AndNoneIsWritten()
    {
        var read = Reread(Entry("api", Web));
        Assert.Null(read[0].Setup);
        Assert.False(TeamLinks.ToFileJson(read)[0]!.AsObject().ContainsKey("setup"));
    }

    [Theory]
    [InlineData("https://ann:hunter2pass@docs.example.com/start")]
    [InlineData("https://docs.example.com/start?api_key=hunter2pass")]
    [InlineData("https://docs.example.com/start#access_token=hunter2pass")]
    public void APasswordInTheDocsAddress_IsInNeitherTheFileNorTheAnswer_AndThePartIsNamed(string docs)
    {
        // on write
        var file = TeamLinks.ToFileJson([Entry("api", Web, setup: new LinkFileSetup(DocsUrl: docs, AuthType: "bearer"))]).ToJsonString();
        Assert.DoesNotContain("hunter2pass", file);
        // on read, of a file somebody else wrote
        foreach (var e in new[] { TeamLinkMatch.Parse(JsonNode.Parse(file), out _)[0], FromFile("api", """{ "address": "https://api.example.com" }""", $$"""{ "docsUrl": "{{docs}}" }""") })
        {
            var json = Setup(e);
            Assert.DoesNotContain("hunter2pass", json.ToJsonString() + TeamLinks.ToFileJson([e]).ToJsonString());
            Assert.Null(json["docsUrl"]);
            Assert.Equal(["docsUrl"], Hidden(json));
            Assert.Equal("https://api.example.com", Text(json, "address")![..23]);
            Assert.Empty(e.Hidden); // the match of the entry is not changed by it
        }
    }

    // ---- for the window

    [Fact]
    public void TheSetup_HasTheContractShape_AndTheServiceInParts()
    {
        var json = Setup(Entry("mcp", new LinkService(Command: "npx.cmd", Args: ["-y", "", "@scope/server"])));
        Assert.Equal(["connectionKind", "address", "command", "args", "imap", "smtp", "provider", "docsUrl", "authType", "authName", "uses", "hidden", "blocked"], json.Select(p => p.Key));
        Assert.Equal("npx", Text(json, "command"));
        Assert.Equal(["-y", "", "@scope/server"], json["args"]!.AsArray().Select(a => a!.GetValue<string>()));
        Assert.Null(json["connectionKind"]);
        Assert.Null(json["uses"]);
        Assert.Null(json["blocked"]);
        Assert.Empty(Hidden(json));
    }

    [Theory]
    [InlineData("cli", "gh.exe", "gh")]
    [InlineData("cli", "az.CMD", "az")]
    [InlineData("mcp", "node.Exe", "node")]
    [InlineData("mcp", "tool.bat", "tool")]
    [InlineData("cli", "tool.com", "tool")]
    [InlineData("cli", "tool.exe.cmd", "tool.exe")]
    [InlineData("cli", "python3.12", "python3.12")]
    [InlineData("cli", "my.tool", "my.tool")]
    [InlineData("cli", ".exe", ".exe")]
    public void TheProgramsName_HasNoWindowsEnding_AndTheServiceKeepsItsOwn(string type, string inFile, string filled)
    {
        var entry = Entry(type, new LinkService(Command: inFile));
        Assert.Equal(filled, Text(Setup(entry), "command"));
        Assert.Equal(inFile, entry.Service.Command);
    }

    [Theory]
    [InlineData("imapHost", "email")]
    [InlineData("site", "website")]
    [InlineData("client_id", "oauth")]
    [InlineData("token_endpoint", "oauth")]
    [InlineData("token", "secret")]
    public void AnOlderFilesConnection_TellsItsKindByItsFields(string field, string kind) =>
        Assert.Equal(kind, Text(Setup(Entry("connection", new LinkService(), fields: [new LinkField(field, field, false)])), "connectionKind"));

    [Fact]
    public void TheKindInTheFile_WinsOverTheFields() =>
        Assert.Equal("secret", Text(Setup(Entry("connection", new LinkService(), fields: [new LinkField("site", "Site", false)], setup: new LinkFileSetup(ConnectionKind: "secret"))), "connectionKind"));

    [Fact]
    public void TheConnectionItUses_IsGivenWhole()
    {
        var mail = Entry("connection", new LinkService(Imap: "imap.x.test:993", Smtp: "smtp.x.test:587"), "Mail login", "ann@x.test", [new LinkField("password", "Password", true)], note: "ask Ann",
            setup: new LinkFileSetup(ConnectionKind: "email"), key: "connection:2");
        var all = Reread(Entry("email", new LinkService(Imap: "imap.x.test:993", Smtp: "smtp.x.test:587"), connection: "connection:2"), mail);
        var uses = TeamLinkMatch.ToJson(TeamLinkMatch.Match(all, [])[0], all)["setup"]!["uses"]!.AsObject();
        Assert.Equal("""{"name":"Mail login","connectionKind":"email","account":"ann@x.test","fields":[{"key":"password","label":"Password","secret":true}],"note":"ask Ann","hidden":[],"imap":"imap.x.test:993","smtp":"smtp.x.test:587"}""",
            uses.ToJsonString());
    }

    [Theory]
    [InlineData("name")]
    [InlineData("address")]
    [InlineData("command")]
    [InlineData("argument")]
    [InlineData("imap")]
    [InlineData("account")]
    [InlineData("field")]
    [InlineData("docs")]
    [InlineData("authName")]
    [InlineData("usesName")]
    [InlineData("invisible")]
    public void HiddenCharacters_BlockTheWholeSetup(string where)
    {
        const string bad = "a\u202Eb";
        var web = new LinkService(Address: "https://api.example.com/" + bad);
        LinkEntryData? uses = null;
        var e = where switch
        {
            "name" => Entry("api", Web, name: bad),
            "address" => Entry("api", web),
            "command" => Entry("mcp", new LinkService(Command: bad, Args: ["x"])),
            "argument" => Entry("mcp", new LinkService(Command: "npx", Args: ["x", bad])),
            "imap" => Entry("email", new LinkService(Imap: bad + ":993")),
            "account" => Entry("api", Web, account: bad),
            "field" => Entry("connection", new LinkService(), fields: [new LinkField("token", bad, true)]),
            "docs" => Entry("api", Web, setup: new LinkFileSetup(DocsUrl: "https://docs.example.com/" + bad, AuthType: "bearer")),
            "authName" => Entry("api", Web, setup: new LinkFileSetup(AuthType: "header", AuthName: bad)),
            "invisible" => Entry("api", Web, name: "\u3164"),
            _ => Entry("api", Web),
        };
        if (where == "usesName") uses = Entry("connection", new LinkService(), name: bad);
        var json = Setup(Reread(e)[0], uses);
        Assert.Equal(TeamLinkGuide.BlockedWhy, Text(json, "blocked"));
        Assert.All(json.Where(p => p.Key != "blocked"), p => Assert.True(p.Value is null or JsonArray { Count: 0 }, $"{p.Key} is not empty"));
    }

    [Fact]
    public void ANoteOfSeveralLines_BlocksNothing()
    {
        var json = Setup(Entry("api", Web, note: "one\ntwo"), Entry("connection", new LinkService(), note: "one\ntwo"));
        Assert.Null(json["blocked"]);
        Assert.Equal("one\ntwo", json["uses"]!["note"]!.GetValue<string>());
    }

    [Fact]
    public void AHiddenOrCutPart_IsNull_AndNamed()
    {
        var longText = new string('a', 400);
        string Long(string start, int max) => TeamLinkClean.Cut(start + longText + longText, max);

        var address = Setup(Entry("api", new LinkService(Address: Long("https://api.example.com/", TeamLinks.MaxService), Provider: "login.example.com")));
        Assert.Null(address["address"]);
        Assert.Equal("login.example.com", Text(address, "provider"));
        Assert.Equal(["address"], Hidden(address));

        // a password taken out of an address leaves no mark in it: only the entry's list says so
        var password = Setup(Entry("api", Web, hidden: ["address"]));
        Assert.Null(password["address"]);
        Assert.Equal(["address"], Hidden(password));

        var args = Setup(Entry("mcp", new LinkService(Command: "npx", Args: ["--api-key", "[hidden]"])));
        Assert.Equal("npx", Text(args, "command"));
        Assert.Empty(args["args"]!.AsArray());
        Assert.Equal(["args"], Hidden(args));

        // as many arguments as the limit: some may be gone
        Assert.Equal(["args"], Hidden(Setup(Entry("mcp", new LinkService(Command: "npx", Args: [.. Enumerable.Repeat("x", TeamLinks.MaxArgs)])))));

        var server = Setup(Reread(Entry("email", new LinkService(Imap: TeamLinkClean.Cut(longText, TeamLinks.MaxName) + ":993", Smtp: "smtp.x.test:587")))[0]);
        Assert.Null(server["imap"]);
        Assert.Equal("smtp.x.test:587", Text(server, "smtp"));
        Assert.Equal(["address"], Hidden(server));

        var uses = Setup(Entry("api", Web), Entry("connection", new LinkService(), name: Long("", TeamLinks.MaxName), note: Long("", TeamLinks.MaxNote), hidden: ["account"],
            fields: [new LinkField("token", "Token", true), new LinkField(Long("", TeamLinks.MaxLabel), "x", true)]))["uses"]!.AsObject();
        Assert.Equal(("", ""), (Text(uses, "name"), Text(uses, "note")));
        Assert.Null(uses["account"]);
        Assert.Equal("token", Assert.Single(uses["fields"]!.AsArray())!["key"]!.GetValue<string>());
        Assert.Equal(["account", "note", "label"], Hidden(uses));
    }

    // ---- a stored Ready item

    [Fact]
    public void AStoredEntry_KeepsTheConnectionItUses_AndAnOlderOneHasNone()
    {
        var all = Reread(Entry("api", Web, connection: "connection:2"), Entry("connection", new LinkService(), "Key", fields: [new LinkField("token", "Token", true)],
            setup: new LinkFileSetup(ConnectionKind: "secret"), key: "connection:2"));
        var stored = TeamReadyChecklist.WithExtras(TeamReadyChecklist.StoredEntry(all[0], all), false, ["api:9"]);

        var entry = TeamReadyChecklist.EntryOf(stored)!;
        Assert.Equal("Key", entry.Connection);
        Assert.Equal("Key", entry.Uses!.Name);
        Assert.Equal(["api:9"], TeamReadyChecklist.ExtrasOf(stored).Taken);

        var old = JsonNode.Parse(stored)!.AsObject();
        old.Remove("uses");
        Assert.Null(TeamReadyChecklist.EntryOf(old.ToJsonString())!.Uses);
        // a manifest's entry cannot bring its own
        Assert.Null(TeamLinkMatch.Parse(new JsonArray(JsonNode.Parse(stored)), out _)[0].Uses);
    }

    [Fact]
    public void AStoredUses_ThatIsNoConnection_IsIgnored()
    {
        var stored = JsonNode.Parse(TeamReadyChecklist.StoredEntry(Entry("api", Web), []))!.AsObject();
        stored["uses"] = TeamLinks.ToFileJson([Entry("api", Web)])[0]!.DeepClone();
        Assert.Null(TeamReadyChecklist.EntryOf(stored.ToJsonString())!.Uses);
    }

    // ---- what may be linked

    private static LinkCandidateData Cand(long id, string address, string type = "api", string? provider = null) => new(id, type, "Mine", new LinkService(Address: address, Provider: provider), null, false, false, true);

    [Fact]
    public void AConfirmedTarget_MayBeLinked_OnlyOfTheSameType_WithTheSameLine_AndWithoutRules()
    {
        LinkCandidateData[] here = [Cand(1, "https://api.example.com/v1"), Cand(2, "https://mine.example.com"), Cand(3, "https://mine.example.com", "website")];
        var match = TeamLinkMatch.Match([Entry("api", Web)], here).Single();
        bool May(long id, bool rules = false, string? confirmed = null) => TeamLinkMatch.MayLink(match, new LinkChoice("api:1", id, rules, confirmed), () => here);

        Assert.True(May(1));
        Assert.True(May(1, rules: true, confirmed: "anything")); // a candidate: as before
        Assert.False(May(2));
        Assert.True(May(2, confirmed: "https://mine.example.com"));
        Assert.False(May(2, confirmed: "https://mine.example.com/"));
        Assert.False(May(2, confirmed: ""));
        Assert.False(May(2, rules: true, confirmed: "https://mine.example.com"));
        Assert.False(May(3, confirmed: "https://mine.example.com"));
        Assert.False(May(9, confirmed: "https://mine.example.com"));
    }

    [Fact]
    public void TheSameAddressWithoutTheFilesSignIn_IsNoCandidate_ButMayBeLinkedWhenConfirmed()
    {
        LinkCandidateData[] here = [Cand(1, "https://api.example.com/v1")];
        var match = TeamLinkMatch.Match([Entry("api", Web with { Provider = "login.example.com" })], here).Single();
        Assert.Empty(match.Candidates);
        Assert.True(TeamLinkMatch.MayLink(match, new LinkChoice("api:1", 1, false, "https://api.example.com/v1"), () => here));
    }
}
