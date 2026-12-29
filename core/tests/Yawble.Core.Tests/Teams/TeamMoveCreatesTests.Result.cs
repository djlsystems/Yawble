using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

/// <summary>What the cloud is told when a move that creates is ready: the lists by name, and the counts of its secrets.</summary>
public partial class TeamMoveCreatesTests
{
    /// <summary>The message as it goes over the link.</summary>
    private static JsonObject Wire(MoveReady ready)
    {
        var sent = new List<JsonObject>();
        using var http = new HttpClient();
        new HttpTeamMoveCloud(http, () => null, sent.Add).Ready(ready);
        return Assert.Single(sent);
    }

    private static void TwilioIsTaken(Pc target) =>
        target.Sql($"INSERT INTO apis (name, base_url, kind, enabled_all, created_at, updated_at) VALUES ('Twilio', 'https://other.example', 'http', 0, {MoveRig.At})");

    [Fact]
    public async Task Ready_NamesWhatWasMade_AndCountsVariablesAndValuesTogether()
    {
        var m = await Arrived(here: TwilioIsTaken);

        // Three were carried: the variable, the mailbox's password and the token. The sign-in is done again.
        Assert.Equal("""
            {"type":"move.ready","moveId":"move0123456789abcdef0123456789ab","ok":true,"checks":2,"failed":[],"secretsCarried":3,"secretsSetAgain":1,"linksCreated":[{"name":"Calendar","kind":"api"},{"name":"Twilio 2","kind":"api","was":"Twilio"},{"name":"Gmail","kind":"email"}],"linksReused":[],"linksNeedSecret":[{"name":"Calendar","kind":"api"}],"linksOff":[]}
            """, Wire(m.Cloud.Readies[^1]).ToJsonString());
    }

    [Fact]
    public async Task WithoutSecrets_TheListsAreThoseOfThePreview_AndThereAreNoCounts()
    {
        var m = await NewMove(TwilioIsTaken);
        var source = await m.ToSource("teams.movePreview", ("role", "source"), ("links", true));
        var before = (await m.ToTarget("teams.movePreview", ("role", "target"), ("links", true), ("linkPlan", source["linkPlan"]!.DeepClone())))["links"]!;
        await Send(m, secrets: false);
        var after = Wire((await Receive(m))!);

        static List<string> Of(JsonNode? list) => [.. list!.AsArray().Select(i => $"{i!["kind"]} {i["was"] ?? i["name"]}")];
        Assert.Equal(Of(before["create"]), Of(after["linksCreated"]));
        Assert.Equal(Of(before["reuse"]), Of(after["linksReused"]));
        Assert.Equal(Of(before["needSecret"]), Of(after["linksNeedSecret"]));
        Assert.Equal(Of(before["off"]), Of(after["linksOff"]));
        Assert.Equal(3, Of(after["linksNeedSecret"]).Count);
        Assert.False(after.ContainsKey("secretsCarried"));
        Assert.False(after.ContainsKey("secretsSetAgain"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheMoveNotes_NameAHireListRoleThatIsNotHere_WhetherTheMoveCreatesOrNot(bool links)
    {
        var m = await NewMove();
        foreach (var role in new[] { "Painter", "tester" })
            m.Source.Sql("INSERT INTO team_hire_list (team_id, role, agent, model, position) VALUES ($t, $r, 'claude', NULL, 0)", ("$t", m.TeamId), ("$r", role));
        await Send(m, secrets: false, links: links);
        Assert.True((await Receive(m, links))!.Ok);
        Assert.Equal(["The hire list role 'Painter' is not on this computer: add it under Settings > Teams > Roles"], Lines(m).Where(l => l.Contains("hire list role", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task AFieldThatWasNotCarried_IsCountedToSetAgain()
    {
        var m = await NewMove();
        m.Source.Sql("UPDATE connections SET fields = json_insert(fields, '$[#]', json('{\"key\":\"second\",\"label\":\"Second\",\"secret\":true}')) WHERE name = 'Twilio account'");
        await Send(m, secrets: true);
        var ready = (await Receive(m))!;
        Assert.Equal((3, 2), (ready.SecretsCarried, ready.SecretsSetAgain));
        Assert.Contains(new MoveLinkItem("Twilio", "api"), ready.Links!.NeedSecret);
    }

    [Theory]
    [InlineData(false, false)]
    public async Task AMoveThatDoesNotCreate_SendsExactlyWhatItSentBefore(bool source, bool target)
    {
        var m = await NewMove();
        await Send(m, secrets: true, links: source);
        var ready = Wire((await Receive(m, target))!);
        Assert.Equal(["type", "moveId", "ok", "checks", "failed", "secretsCarried", "secretsSetAgain"], ready.Select(p => p.Key));
    }

    [Fact]
    public void TheMessage_HoldsAtMost50EntriesPerList()
    {
        List<MoveLinkItem> many = [.. Enumerable.Range(1, 60).Select(i => new MoveLinkItem("API " + i, "api"))];
        var message = Wire(new MoveReady(MoveId, true, 2, []) { Links = new MoveLinkLists(many, many, many, many) });
        foreach (var list in new[] { "linksCreated", "linksReused", "linksNeedSecret", "linksOff" }) Assert.Equal(50, message[list]!.AsArray().Count);
    }

    [Fact]
    public void ALongOrOddName_IsCleanedAndCutTo100Characters()
    {
        var entry = new string('x', 150);
        var setup = new SetupData([new SetupEntry("api:1", TeamLinks.Api, entry, null)], []);
        var made = new LinkCreateResult([new LinkMade("api:1", TeamLinks.Api, entry + " 2", 1)], [], [], [], [], [], [], [], new Dictionary<string, long>(), []);
        var item = Assert.Single(MoveLinkLists.Of(setup, made).Created);
        Assert.True(item.Name.Length <= 100 && item.Was!.Length <= 100);
    }
}
