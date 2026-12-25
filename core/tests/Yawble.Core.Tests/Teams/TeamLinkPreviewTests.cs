using Xunit;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

/// <summary>The preview of a move that creates is one pure read that says what Apply then does, by the same matching and naming code.</summary>
public class TeamLinkPreviewTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<MoveRig> MixedPackage()
    {
        var r = await MoveRig.Start(Ct);
        var twilio = r.SrcConn("Twilio", "secret", MoveRig.FieldsJson(("region", false, "us"), ("token", true, null)));
        r.SrcApi("Twilio", "https://api.twilio.com", twilio);                    // its name is taken here by another address: created as "Twilio 2"
        r.SrcApi("Orders", "https://orders.example.com");                         // the same service is here as "Orders Prod": reused, renamed
        var gmail = r.SrcConn("Gmail", "email", MoveRig.MailFields());
        r.SrcMailbox("Gmail", gmail);                                             // created, needs a password
        r.SrcMcp("files", "npx", "[\"-y\",\"x\"]", env: "[{\"name\":\"API_KEY\",\"secret\":true}]");   // created, off, needs a secret
        r.SrcCli("gh");                                                           // here already: reused
        r.SrcCli("az");                                                           // created, off
        r.SrcApi("Dup", "https://dup.example.com");                               // two entries that want the same free name
        r.SrcMcp("Dup", "npx");
        r.SrcApi("Bad", "https://bad.example.com");
        MoveRig.Sql(r.TargetDb, $"INSERT INTO apis (name, base_url, kind, created_at, updated_at) VALUES ('Twilio', 'https://elsewhere.example.com', 'http', {MoveRig.At})");
        MoveRig.Sql(r.TargetDb, $"INSERT INTO apis (name, base_url, kind, created_at, updated_at) VALUES ('Orders Prod', 'https://orders.example.com', 'http', {MoveRig.At})");
        MoveRig.Sql(r.TargetDb, $"INSERT INTO integrations (kind, name, enabled_all, created_at, updated_at) VALUES ('cli', 'gh', 0, {MoveRig.At})");
        return r;
    }

    private static LinkCreateRequest WithBadEntry(LinkCreateRequest req) =>
        req with { Setup = new SetupData([.. req.Setup.Entries.Select(e => e.Name == "Bad" ? e with { BaseUrl = "ftp://not-web" } : e)], req.Setup.Skipped) };

    [Fact]
    public async Task ForAMixedPackage_ThePreviewsListsAreWhatApplyThenDoes_NamesKindsReuseAndRenames()
    {
        await using var r = await MixedPackage();
        var request = WithBadEntry(r.Request());
        var before = r.TargetCount("SELECT (SELECT count(*) FROM apis) + (SELECT count(*) FROM connections) + (SELECT count(*) FROM mcp_servers) + (SELECT count(*) FROM integrations) + (SELECT count(*) FROM email_integrations) + (SELECT count(*) FROM move_created) + (SELECT count(*) FROM integration_aliases) + (SELECT count(*) FROM api_teams)");

        var preview = r.Create.Preview(request);
        Assert.Equal(before, r.TargetCount("SELECT (SELECT count(*) FROM apis) + (SELECT count(*) FROM connections) + (SELECT count(*) FROM mcp_servers) + (SELECT count(*) FROM integrations) + (SELECT count(*) FROM email_integrations) + (SELECT count(*) FROM move_created) + (SELECT count(*) FROM integration_aliases) + (SELECT count(*) FROM api_teams)"));   // it wrote nothing

        var result = r.Create.Apply(request);

        string Here(LinkPreviewEntry p) => p.As ?? p.Name;
        Assert.Equal(result.Created.Select(m => (m.Key, m.Type, m.Name)).Order(), preview.Entries.Where(p => p.State == LinkPreviewState.Create).Select(p => (p.Key, p.Type, Here(p))).Order());
        Assert.Equal(result.Reused.Select(m => (m.Key, m.Type, m.Name)).Order(), preview.Entries.Where(p => p.State == LinkPreviewState.Reuse).Select(p => (p.Key, p.Type, Here(p))).Order());
        Assert.Equal(result.Renamed.Select(m => (m.Key, m.Type, m.Name, m.As)).Order(), preview.Entries.Where(p => p.As is not null).Select(p => (p.Key, p.Type, p.Name, p.As!)).Order());
        Assert.Equal(result.NotCreated.Select(m => (m.Key, m.Type, m.Name, m.Why)).Order(), preview.Entries.Where(p => p.State == LinkPreviewState.NotCreated).Select(p => (p.Key, p.Type, p.Name, p.Why!)).Order());

        // the facts the test is about: they really happened
        Assert.Contains(result.Renamed, m => m is { Name: "Twilio", As: "Twilio 2" });
        Assert.Contains(result.Renamed, m => m is { Name: "Orders", As: "Orders Prod" });
        Assert.Equal(2, result.Created.Count(m => m.Name.StartsWith("Dup", StringComparison.Ordinal)));   // the second one wanting "Dup" got the next free name
        Assert.Contains(result.Reused, m => m.Name == "gh");
        Assert.Contains(result.NotCreated, m => m.Name == "Bad");
    }

    /// <summary>What the cloud is told after the move is what the preview said before it, list by list.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheListsAfterTheMove_HaveTheEntriesOfThePreview(bool aConnectionNobodyUses)
    {
        await using var r = await MixedPackage();
        // One that is on for all teams here (nothing waits for an Allow), and one whose Connection needs nothing while its own variable is open.
        r.SrcMcp("shared", "npx", "[\"-y\",\"shared\"]");
        MoveRig.Sql(r.TargetDb, $"INSERT INTO mcp_servers (name, command, args, env, transport, auth, enabled_all, created_at, updated_at) VALUES ('shared here', 'npx', '[\"-y\",\"shared\"]', '[]', 'stdio', '{{\"type\":\"none\",\"header\":null}}', 1, {MoveRig.At})");
        r.SrcMcp("notes", "npx", "[\"-y\",\"notes\"]", connection: r.SrcConn("Notes", "secret", MoveRig.FieldsJson(("region", false, "us"))));
        r.SrcApi("Calendar", "https://calendar.example.com", r.SrcConn("Calendar", "oauth", MoveRig.FieldsJson(("access_token", true, null))));
        var request = WithBadEntry(r.Request());
        request = request with
        {
            Setup = new SetupData([.. request.Setup.Entries.Select(e =>
                e is { Type: TeamLinks.Mcp, Name: "notes" } ? e with { Env = [new SetupField("HOME_DIR", "", false, null, true)] }
                : aConnectionNobodyUses && e is { Type: TeamLinks.Api, Name: "Twilio" } ? e with { Connection = null } : e)], request.Setup.Skipped),
        };

        var preview = r.Create.Preview(request);
        var lists = MoveLinkLists.Of(request.Setup, r.Create.Apply(request));

        static IEnumerable<string> Before(IEnumerable<LinkPreviewItem> items) => items.Select(i => $"{i.Kind} {i.Name}");
        static IEnumerable<string> After(IEnumerable<MoveLinkItem> items) => items.Select(i => $"{i.Kind} {i.Was ?? i.Name}");
        Assert.Equal(Before(preview.Create), After(lists.Created));
        Assert.Equal(Before(preview.Reuse), After(lists.Reused));
        Assert.Equal(Before(preview.NeedSecret), After(lists.NeedSecret));
        Assert.Equal(Before(preview.Off), After(lists.Off));

        Assert.Contains(new MoveLinkItem("Twilio 2", TeamLinks.Api, "Twilio"), lists.Created);
        Assert.Contains(new MoveLinkItem("shared here", TeamLinks.Mcp, "shared"), lists.Reused);
        Assert.DoesNotContain(lists.Off, i => i.Was == "shared");
        Assert.Contains(lists.Off, i => i.Name == "gh");
        Assert.Contains(lists.NeedSecret, i => i.Name == "notes");
        Assert.Contains(lists.NeedSecret, i => i.Name == "Calendar");
        Assert.Equal(aConnectionNobodyUses, lists.Created.Any(i => i.Kind == TeamLinks.Connection));
    }

    [Fact]
    public async Task TheWireLists_NameWhatIsCreatedReusedOffNeedingASecretRenamedOrNotCreated_AndFoldAConnectionIntoItsIntegration()
    {
        await using var r = await MixedPackage();
        var preview = r.Create.Preview(WithBadEntry(r.Request()));

        Assert.DoesNotContain(preview.Create, i => i.Kind == TeamLinks.Connection);   // "Twilio" and "Gmail" Connections are named by their API and mailbox
        Assert.Contains(new LinkPreviewItem("Twilio", TeamLinks.Api), preview.Create);
        Assert.Contains(new LinkPreviewItem("Gmail", TeamLinks.Email), preview.Create);
        Assert.Contains(new LinkPreviewItem("Orders", TeamLinks.Api), preview.Reuse);
        Assert.Contains(new LinkPreviewItem("gh", TeamLinks.Cli), preview.Reuse);
        Assert.Contains(new LinkPreviewItem("az", TeamLinks.Cli), preview.Off);
        Assert.Contains(new LinkPreviewItem("files", TeamLinks.Mcp), preview.Off);
        Assert.Contains(new LinkPreviewItem("Twilio", TeamLinks.Api, As: "Twilio 2"), preview.Renamed);
        Assert.Contains(preview.NotCreated, i => i is { Name: "Bad", Kind: TeamLinks.Api } && !string.IsNullOrEmpty(i.Why));

        var twilio = Assert.Single(preview.NeedSecret, i => i.Name == "Twilio");
        Assert.Equal(("https://api.twilio.com", false), (twilio.Where, twilio.WhereCut));
        var files = Assert.Single(preview.NeedSecret, i => i.Name == "files");
        Assert.Equal("npx -y x", files.Where);
        Assert.Contains(preview.NeedSecret, i => i.Name == "Gmail");
        Assert.DoesNotContain(preview.NeedSecret, i => i.Name is "Orders" or "gh");   // a reused entry is never written
    }

    [Fact]
    public async Task AnEntryThatDidNotFitIntoThePackage_IsNotCreatedWithItsOwnKind()
    {
        await using var r = await MoveRig.Start(Ct);
        var req = r.Request();
        req = req with { Setup = new SetupData(req.Setup.Entries, [new SetupSkipped("Old CRM", "more than 200 entries", TeamLinks.Api), new SetupSkipped("Legacy", "w")]) };
        var preview = r.Create.Preview(req);
        Assert.Contains(preview.NotCreated, i => i is { Name: "Old CRM", Kind: TeamLinks.Api });
        Assert.Contains(preview.NotCreated, i => i is { Name: "Legacy", Kind: TeamLinks.Connection });
    }

    [Fact]
    public async Task ALongCommand_IsCutAt300_WithWhereCut_AndTheEntryIsStillCreatedInFull()
    {
        await using var r = await MoveRig.Start(Ct);
        var arg = string.Concat(Enumerable.Repeat("long argument ", 30));
        r.SrcMcp("files", "npx", $"[\"{arg}\"]", env: "[{\"name\":\"API_KEY\",\"secret\":true}]");
        var preview = r.Create.Preview(r.Request());
        var item = Assert.Single(preview.NeedSecret);
        Assert.Equal((300, true), (item.Where!.Length, item.WhereCut));
        var result = r.Create.Apply(r.Request());
        Assert.Single(result.Created);
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM mcp_servers WHERE args LIKE '%' || $a || '%'", ("$a", arg)));
    }
}
