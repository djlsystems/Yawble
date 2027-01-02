using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The match of a file's <c>links</c> entries against what this computer has: every state of the contract's table and the edge inputs the
/// card lists. Pure: entries and candidates in, states out; no database, no command, no address.
/// </summary>
public class TeamLinkMatchTests
{
    private static LinkEntryData Entry(string json) => TeamLinkMatch.Parse(new JsonArray(JsonNode.Parse(json)), out _).Single();

    private static string Api(string address, string? account = "ann@example.com", string hidden = "", string key = "api:1", string name = "Billing", string connection = "connection:2") =>
        $$"""
        { "key": "{{key}}", "type": "api", "name": "{{name}}", "service": { "address": "{{address}}" }, "account": {{(account is null ? "null" : "\"" + account + "\"")}},
          "fields": [], "scopes": [], "connection": "{{connection}}", "neededBy": ["the team"], "note": "", "hidden": [{{hidden}}], "rules": [] }
        """;

    private static LinkCandidateData Cand(long id, string address, string? account = "ann@example.com", string name = "Billing", bool everyTeam = false, string type = "api", bool signIn = true) =>
        new(id, type, name, new LinkService(Address: address), account, signIn, everyTeam, true);

    private static LinkMatchResult One(string entry, params LinkCandidateData[] candidates) =>
        TeamLinkMatch.Match([Entry(entry)], candidates).Single();

    // ---- the states

    [Fact]
    public void Suggested_ExactlyOneCandidate_SameServiceAndConfirmedAccount()
    {
        var r = One(Api("https://api.example.com/v1"), Cand(7, "https://api.example.com/v1"), Cand(8, "https://other.example.com/v1"));
        Assert.Equal(TeamLinkMatch.Suggested, r.State);
        Assert.Equal(7, r.SuggestedId);
        Assert.Equal(TeamLinkMatch.Same, r.Candidates.Single().Match);
    }

    [Fact]
    public void Choose_AnotherAccount_IsOfferedButNeverPreselected()
    {
        var r = One(Api("https://api.example.com/v1"), Cand(7, "https://api.example.com/v1", "bob@example.com"));
        Assert.Equal(TeamLinkMatch.Choose, r.State);
        Assert.Null(r.SuggestedId);
        Assert.Equal(TeamLinkMatch.OtherAccount, r.Candidates.Single().Match);
    }

    [Theory]
    [InlineData(false)] // the candidate's account is not known
    [InlineData(true)]  // the file's account is not known
    public void Choose_AnAccountThatIsNotConfirmed(bool fileSide)
    {
        var r = fileSide ? One(Api("https://api.example.com/v1", account: null), Cand(7, "https://api.example.com/v1"))
            : One(Api("https://api.example.com/v1"), Cand(7, "https://api.example.com/v1", account: null));
        Assert.Equal(TeamLinkMatch.Choose, r.State);
        Assert.Equal(TeamLinkMatch.Unconfirmed, r.Candidates.Single().Match);
    }

    [Fact]
    public void Choose_TwoEqualCandidates_NoneIsPreselected()
    {
        var r = One(Api("https://api.example.com/v1"), Cand(7, "https://api.example.com/v1"), Cand(8, "https://api.example.com/v1"));
        Assert.Equal(TeamLinkMatch.Choose, r.State);
        Assert.Null(r.SuggestedId);
        Assert.Equal([7L, 8L], r.Candidates.Select(c => c.Id));
        Assert.All(r.Candidates, c => Assert.Equal(TeamLinkMatch.Same, c.Match));
    }

    [Fact]
    public void Missing_WhenNothingIsSuitable()
    {
        var r = One(Api("https://api.example.com/v1"));
        Assert.Equal(TeamLinkMatch.Missing, r.State);
        Assert.Empty(r.Candidates);
        Assert.Null(r.SuggestedId);
        Assert.Null(r.Differs);
    }

    [Fact]
    public void Missing_ACandidateOfAnotherTypeNeverCounts()
    {
        var r = One(Api("https://api.example.com/v1"), Cand(7, "https://api.example.com/v1", type: "website"));
        Assert.Equal(TeamLinkMatch.Missing, r.State);
    }

    [Fact]
    public void Ready_TheSameServiceAndAccountIsOnForEveryTeam()
    {
        var r = One(Api("https://api.example.com/v1"), Cand(7, "https://api.example.com/v1", everyTeam: true));
        Assert.Equal(TeamLinkMatch.Ready, r.State);
        Assert.Null(r.SuggestedId);
    }

    [Fact]
    public void ACandidateOnForEveryTeam_WithAnotherAccount_IsNotReady()
    {
        var r = One(Api("https://api.example.com/v1"), Cand(7, "https://api.example.com/v1", "bob@example.com", everyTeam: true));
        Assert.Equal(TeamLinkMatch.Choose, r.State);
    }

    [Fact]
    public void ViaIntegration_AConnectionOnlyIntegrationsUse()
    {
        var connection = """
            { "key": "connection:2", "type": "connection", "name": "Billing login", "service": {}, "account": "ann@example.com",
              "fields": [{ "key": "token", "label": "Token", "secret": true }], "neededBy": ["API Billing"], "hidden": [] }
            """;
        var entries = TeamLinkMatch.Parse(new JsonArray(JsonNode.Parse(connection), JsonNode.Parse(Api("https://api.example.com/v1"))), out _);
        var results = TeamLinkMatch.Match(entries, []);
        Assert.Equal(TeamLinkMatch.ViaIntegration, results.Single(r => r.Entry.Type == "connection").State);
        Assert.Equal(TeamLinkMatch.Missing, results.Single(r => r.Entry.Type == "api").State);
    }

    [Fact]
    public void AConnectionAProgramReads_IsNotViaIntegration()
    {
        var connection = """
            { "key": "connection:2", "type": "connection", "name": "Billing login", "service": {}, "account": "ann@example.com",
              "fields": [{ "key": "token", "label": "Token", "secret": true }], "neededBy": ["API Billing", "program build"], "hidden": [] }
            """;
        var entries = TeamLinkMatch.Parse(new JsonArray(JsonNode.Parse(connection), JsonNode.Parse(Api("https://api.example.com/v1"))), out _);
        Assert.Equal(TeamLinkMatch.Missing, TeamLinkMatch.Match(entries, []).Single(r => r.Entry.Type == "connection").State);
    }

    [Fact]
    public void ACommand_IsNeverSuggested_ItsAccountIsNotKnown()
    {
        const string cli = """{ "key": "cli:1", "type": "cli", "name": "gh", "service": { "command": "gh.exe" }, "account": null, "fields": [], "connection": null, "hidden": [] }""";
        var r = One(cli, new LinkCandidateData(4, "cli", "GitHub CLI", new LinkService(Command: "GH.exe"), null, false, false, true));
        Assert.Equal(TeamLinkMatch.Choose, r.State);
        Assert.Null(r.SuggestedId);
        Assert.Equal(TeamLinkMatch.Unconfirmed, r.Candidates.Single().Match);
    }

    [Fact]
    public void ACommandOnForEveryTeam_IsReady()
    {
        const string cli = """{ "key": "cli:1", "type": "cli", "name": "gh", "service": { "command": "gh.exe" }, "account": null, "fields": [], "connection": null, "hidden": [] }""";
        var r = One(cli, new LinkCandidateData(4, "cli", "GitHub CLI", new LinkService(Command: "GH.exe"), null, false, true, true));
        Assert.Equal(TeamLinkMatch.Ready, r.State);
        Assert.Null(r.SuggestedId);
    }

    [Theory]
    [InlineData("node.exe", "node")]
    [InlineData("npx", "NPX.CMD")]
    public void AProgramsWindowsEnding_DoesNotMakeItAnotherService_ButOtherArgumentsDo(string inFile, string here)
    {
        var mcp = $$"""{ "key": "mcp:1", "type": "mcp", "name": "files", "service": { "command": "{{inFile}}", "args": ["-y", "server-a"] }, "fields": [], "hidden": [] }""";
        var r = One(mcp, new LinkCandidateData(4, "mcp", "files", new LinkService(Command: here, Args: ["-y", "server-a"]), null, false, false, true));
        Assert.Equal((TeamLinkMatch.Suggested, TeamLinkMatch.Same), (r.State, r.Candidates.Single().Match));
        Assert.Null(r.Differs);

        var other = One(mcp, new LinkCandidateData(4, "mcp", "files", new LinkService(Command: here, Args: ["-y", "server-b"]), null, false, false, true));
        Assert.Equal(TeamLinkMatch.Missing, other.State);
        Assert.NotNull(other.Differs);
    }

    [Fact]
    public void AnotherDottedName_IsStillAnotherProgram() =>
        Assert.NotEqual(TeamLinkMatch.ServiceKey(new LinkService(Command: "python3.12")), TeamLinkMatch.ServiceKey(new LinkService(Command: "python3")));

    [Fact]
    public void AnMcpServerWithNoConnectionAndNoFields_StaysSuggested()
    {
        const string mcp = """{ "key": "mcp:1", "type": "mcp", "name": "files", "service": { "command": "npx", "args": ["-y", "server-a"] }, "fields": [], "hidden": [] }""";
        var r = One(mcp, new LinkCandidateData(4, "mcp", "files", new LinkService(Command: "npx", Args: ["-y", "server-a"]), null, false, false, true));
        Assert.Equal(TeamLinkMatch.Suggested, r.State);
    }

    private const string ConnectionNoService = """{ "key": "connection:1", "type": "connection", "name": "OpenAI", "service": {}, "account": "ann@example.com", "fields": [], "neededBy": ["program build"], "hidden": [] }""";

    [Fact]
    public void TwoConnectionsWithNoKnownService_AreNotTheSameService_EvenWithAnEqualAccount()
    {
        var r = One(ConnectionNoService,
            new LinkCandidateData(3, "connection", "GitHub", new LinkService(), "bob@example.com", true, false, true),
            new LinkCandidateData(4, "connection", "GitHub 2", new LinkService(), "ann@example.com", true, false, true));
        Assert.Equal(TeamLinkMatch.Choose, r.State);
        Assert.Null(r.SuggestedId);
        Assert.Equal([4L, 3L], r.Candidates.Select(c => c.Id));
        Assert.Equal([TeamLinkMatch.Unconfirmed, TeamLinkMatch.OtherAccount], r.Candidates.Select(c => c.Match));
    }

    [Fact]
    public void AMailboxConnection_WithEqualServersAndAccount_IsStillSuggested()
    {
        const string mail = """{ "key": "connection:1", "type": "connection", "name": "Mail", "service": { "imap": "imap.example.com:993", "smtp": "smtp.example.com:587" }, "account": "ann@example.com", "fields": [], "neededBy": ["program build"], "hidden": [] }""";
        var r = One(mail, new LinkCandidateData(4, "connection", "Mailbox", new LinkService(Imap: "IMAP.example.com:993", Smtp: "smtp.example.com:587"), "ann@example.com", true, false, true));
        Assert.Equal(TeamLinkMatch.Suggested, r.State);
        Assert.Equal(4, r.SuggestedId);
    }

    [Fact]
    public void ATextCutToItsMaximumLength_IsNeverConfirmed()
    {
        var address = "https://api.example.com/" + new string('a', 400);
        var r = One(Api(address), Cand(7, address));
        Assert.Equal(TeamLinkMatch.Choose, r.State);
        Assert.Null(r.SuggestedId);
        Assert.Equal(TeamLinkMatch.Unconfirmed, r.Candidates.Single().Match);

        var longAccount = new string('b', 250) + "@example.com";
        var r2 = One(Api("https://api.example.com/v1", longAccount), Cand(7, "https://api.example.com/v1", longAccount));
        Assert.Equal(TeamLinkMatch.Choose, r2.State);
    }

    [Fact]
    public void ACommandWithOtherArguments_IsAnotherService()
    {
        const string mcp = """{ "key": "mcp:1", "type": "mcp", "name": "files", "service": { "command": "npx", "args": ["-y", "server-a"] }, "fields": [], "hidden": [] }""";
        var r = One(mcp, new LinkCandidateData(4, "mcp", "files", new LinkService(Command: "npx", Args: ["-y", "server-b"]), null, false, false, true));
        Assert.Equal(TeamLinkMatch.Missing, r.State);
    }

    [Fact]
    public void AnOlderFile_MatchesByTypeAndName_AndPreselectsNothing()
    {
        var entries = TeamLinkMatch.FromNeeds(new TeamNeeds { Connections = [new TeamConnectionNeed { Id = "c1", Name = "GitHub" }, new TeamConnectionNeed { Id = "c2", Name = "Stripe" }] });
        var candidates = new[] { Cand(3, "", null, name: "github", type: "connection"), Cand(4, "", null, name: "GitHub", type: "api") };
        var results = TeamLinkMatch.Match(entries, candidates, old: true);
        Assert.Equal(TeamLinkMatch.CheckByName, results[0].State);
        Assert.Null(results[0].SuggestedId);
        Assert.Equal(3, results[0].Candidates.Single().Id);
        Assert.Equal(TeamLinkMatch.NameOnly, results[0].Candidates.Single().Match);
        Assert.Equal(TeamLinkMatch.Missing, results[1].State);
    }

    // ---- the service

    [Theory]
    [InlineData("https://api.example.com/v1/")]            // a last slash does not count
    [InlineData("HTTPS://API.Example.COM/v1")]             // host and scheme letter case
    [InlineData("https://api.example.com:443/v1")]         // the default port filled in
    [InlineData("https://api.example.com/v1?page=2")]      // a query is not the service
    public void TheSameService_WhateverTheSpelling_IsSuggested(string here)
    {
        Assert.Equal(TeamLinkMatch.Suggested, One(Api("https://api.example.com/v1"), Cand(7, here)).State);
    }

    [Theory]
    [InlineData("http://api.example.com/v1")]              // http is not https
    [InlineData("https://api.example.com:8443/v1")]        // another port
    [InlineData("https://eu.api.example.com/v1")]          // a subdomain
    [InlineData("https://api.example.com/v2")]             // another path
    [InlineData("https://api.example.com/V1")]             // a path is case sensitive
    [InlineData("https://api.example.org/v1")]             // another host
    public void AnotherService_IsNeverACandidate(string here)
    {
        var r = One(Api("https://api.example.com/v1"), Cand(7, here));
        Assert.Equal(TeamLinkMatch.Missing, r.State);
        Assert.Empty(r.Candidates);
    }

    [Fact]
    public void TheNameNeverCounts_ForAFileWithLinks()
    {
        var r = One(Api("https://api.example.com/v1", name: "Billing"), Cand(7, "https://api.example.com/v1", name: "Totally other name"));
        Assert.Equal(TeamLinkMatch.Suggested, r.State);
    }

    [Fact]
    public void SameNameAndTypeButAnotherAddress_IsNotACandidate_AndDiffersSaysBoth()
    {
        var r = One(Api("https://api.example.com/v1"), Cand(7, "https://api.example.net/v9"));
        Assert.Equal(TeamLinkMatch.Missing, r.State);
        Assert.Empty(r.Candidates);
        Assert.Contains("https://api.example.com/v1", r.Differs);
        Assert.Contains("https://api.example.net/v9", r.Differs);
    }

    // ---- an account

    [Theory]
    [InlineData("ANN@Example.com ")]
    [InlineData("ann@example.com")]
    public void AnAccount_IsComparedWithoutLetterCaseOrEdgeSpaces(string here)
    {
        Assert.Equal(TeamLinkMatch.Suggested, One(Api("https://api.example.com/v1"), Cand(7, "https://api.example.com/v1", here)).State);
    }

    // ---- a part left out of the file

    [Fact]
    public void AHiddenPart_IsNeverSuggested_AtMostChoose()
    {
        var r = One(Api("https://api.example.com/v1", hidden: "\"address\""), Cand(7, "https://api.example.com/v1"));
        Assert.Equal(TeamLinkMatch.Choose, r.State);
        Assert.Null(r.SuggestedId);
        Assert.Equal(TeamLinkMatch.Unconfirmed, r.Candidates.Single().Match);
    }

    [Fact]
    public void ATextHolding_HiddenMarker_CountsAsHidden_WhateverTheFilesHiddenListSays()
    {
        // the file's hidden list is empty: the file is not trusted
        var hook = "https://dis" + "cord.com/api/web" + "hooks/[hidden]/[hidden]";
        var r = One(Api(hook, hidden: ""), Cand(7, hook));
        Assert.Equal(TeamLinkMatch.Choose, r.State);
        Assert.Null(r.SuggestedId);
    }

    [Fact]
    public void AWebhookHere_CanStillBeOfferedAsChoose_AndTheCandidateShownHasNoSecret()
    {
        var secretPath = "1234567890/" + "AbCdEf-ghIJKL_mnop" + "1234567890QRSTuv";
        var here = "https://dis" + "cord.com/api/web" + "hooks/" + secretPath;
        var inFile = "https://dis" + "cord.com/api/web" + "hooks/[hidden]/[hidden]";
        var r = One(Api(inFile, hidden: "\"address\""), Cand(7, here));
        Assert.Equal(TeamLinkMatch.Choose, r.State);
        var shown = r.Candidates.Single();
        Assert.DoesNotContain("AbCdEf", shown.Service);
        Assert.DoesNotContain("1234567890", shown.Service);
        Assert.DoesNotContain("AbCdEf", TeamLinkMatch.ToJson(r, [r.Entry]).ToJsonString());
    }

    [Fact]
    public void AHiddenAccount_IsNeverConfirmed()
    {
        var r = One(Api("https://api.example.com/v1", account: "[hidden]", hidden: "\"account\""), Cand(7, "https://api.example.com/v1", "[hidden]"));
        Assert.Equal(TeamLinkMatch.Choose, r.State);
    }

    [Fact]
    public void ACandidatesAccount_ThatLooksLikeASecret_IsNotShownAndNotConfirmed()
    {
        var token = "gh" + "p_abcdefghijklmnop" + "qrstuvwxyz0123456789";
        var r = One(Api("https://api.example.com/v1", account: "ann@example.com"), Cand(7, "https://api.example.com/v1", token));
        Assert.Equal(TeamLinkMatch.Choose, r.State);
        Assert.Null(r.Candidates.Single().Account);
        Assert.DoesNotContain("p_abcdef", TeamLinkMatch.ToJson(r, [r.Entry]).ToJsonString());
    }

    [Fact]
    public void AFilesSecretInAService_IsCleanedOnRead()
    {
        var withSecret = "https://example.com/v1?api_key=hunter2pass";
        var entry = Entry(Api(withSecret, hidden: ""));
        Assert.DoesNotContain("hunter2pass", entry.Service.Line());
        Assert.Contains("address", entry.Hidden);
    }

    // ---- a file that is not well formed, and an older one

    [Fact]
    public void AFileWithoutLinks_IsOlder_AnEmptyListIsNot()
    {
        Assert.Empty(TeamLinkMatch.Parse(null, out var oldNull));
        Assert.True(oldNull);
        Assert.Empty(TeamLinkMatch.Parse(new JsonArray(), out var oldEmpty));
        Assert.False(oldEmpty);
        Assert.Empty(TeamLinkMatch.Parse(JsonNode.Parse("\"links\""), out var oldText));
        Assert.True(oldText);
        Assert.Empty(TeamLinkMatch.Parse(JsonNode.Parse("{\"a\":1}"), out var oldObject));
        Assert.True(oldObject);
    }

    [Fact]
    public void MalformedEntries_AreLeftOut_AndTheRestIsRead()
    {
        var list = JsonNode.Parse($$"""
            [ 5, "x", null, [],
              {}, { "key": "", "type": "api" }, { "key": "k1", "type": "toaster" }, { "key": "k2" }, { "key": 7, "type": "api" },
              {{Api("https://api.example.com/v1", key: "good")}},
              {{Api("https://api.example.com/v1", key: "good")}},
              { "key": "bad-shapes", "type": "api", "name": 5, "service": "text", "account": 3, "fields": "x", "scopes": {"a":1}, "neededBy": [1, null, "ok"], "hidden": "address", "rules": [null] } ]
            """);
        var entries = TeamLinkMatch.Parse(list, out var old);
        Assert.False(old);
        Assert.Equal(["good", "bad-shapes"], entries.Select(e => e.Key));
        var bad = entries[1];
        Assert.Equal("", bad.Service.Line());
        Assert.Null(bad.Account);
        Assert.Empty(bad.Fields);
        Assert.Equal(["ok"], bad.NeededBy);
        Assert.Equal(TeamLinkMatch.Missing, TeamLinkMatch.Match(entries, []).Single(r => r.Entry.Key == "bad-shapes").State);
    }

    [Fact]
    public void AnEntryWithNoService_OfANonConnectionType_NeverMatches()
    {
        var r = One("""{ "key": "api:1", "type": "api", "name": "x", "service": {}, "hidden": [] }""", Cand(7, ""));
        Assert.Equal(TeamLinkMatch.Missing, r.State);
    }

    [Fact]
    public void MoreEntriesThanTheLimit_AreCut()
    {
        var many = new JsonArray();
        for (var i = 0; i < TeamLinks.MaxEntries + 20; i++) many.Add(JsonNode.Parse(Api("https://api.example.com/v1", key: "api:" + i)));
        Assert.Equal(TeamLinks.MaxEntries, TeamLinkMatch.Parse(many, out _).Count);
    }

    // ---- linkKey

    private static IReadOnlyList<LinkEntryData> Connections(params string[] names) =>
        TeamLinkMatch.Parse(new JsonArray(names.Select((n, i) => JsonNode.Parse($$"""{ "key": "connection:{{i + 1}}", "type": "connection", "name": "{{n}}", "fields": [], "hidden": [] }""")).ToArray()), out _);

    [Fact]
    public void LinkKey_NoEntryThatCouldDescribeIt_IsLeftOut()
    {
        Assert.Null(TeamLinkMatch.LinkKeyFor(Connections("Stripe"), "GitHub"));
        Assert.Null(TeamLinkMatch.LinkKeyFor([], "GitHub"));
        // an integration of the same name is not a Connection
        Assert.Null(TeamLinkMatch.LinkKeyFor([Entry(Api("https://api.example.com/v1", name: "GitHub"))], "GitHub"));
    }

    [Fact]
    public void LinkKey_OneEntry_IsItsKey_WhateverTheLetterCase()
    {
        Assert.Equal("connection:2", TeamLinkMatch.LinkKeyFor(Connections("Stripe", "GitHub"), "github"));
    }

    [Fact]
    public void LinkKey_TwoPossibleEntries_IsLeftOut()
    {
        Assert.Null(TeamLinkMatch.LinkKeyFor(Connections("GitHub", "Stripe", "GITHUB"), "GitHub"));
    }

    [Fact]
    public void ADependencyMissing_WritesLinkKeyOnlyWhenItHasOne()
    {
        var plain = new DependencyMissing(TeamDependencyCheck.Connection, "GitHub", "add it").ToJson();
        Assert.Equal(["kind", "name", "fix"], plain.Select(p => p.Key));
        var keyed = (new DependencyMissing(TeamDependencyCheck.Connection, "GitHub", "add it") { LinkKey = "connection:1" }).ToJson();
        Assert.Equal(["kind", "name", "fix", "linkKey"], keyed.Select(p => p.Key));
        Assert.Equal("connection:1", keyed["linkKey"]!.GetValue<string>());
    }

    // ---- what the preview says

    [Fact]
    public void TheImportLinkJson_HasTheContractShape()
    {
        var r = One(Api("https://api.example.com/v1"), Cand(7, "https://api.example.com/v1"));
        var json = TeamLinkMatch.ToJson(r, [r.Entry]);
        Assert.Equal(["key", "type", "name", "service", "account", "fields", "scopes", "connection", "neededBy", "note", "hidden", "rules", "state", "candidates", "suggestedId", "differs", "setup"],
            json.Select(p => p.Key));
        Assert.Equal("suggested", json["state"]!.GetValue<string>());
        Assert.Equal(7, json["suggestedId"]!.GetValue<long>());
        Assert.Equal(["id", "name", "service", "account", "match", "works"], json["candidates"]![0]!.AsObject().Select(p => p.Key));
        Assert.Null(json["connection"]); // the entry's Connection is not in this list
    }
}
