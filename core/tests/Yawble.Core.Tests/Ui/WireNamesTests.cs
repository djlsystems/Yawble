using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Teams;
using Yawble.Core.Ui.Routes;
using Xunit;

namespace Yawble.Core.Tests.Ui;

/// <summary>An answer names a team by its uid and a row by its identifier: no integer is left for the database's numbers.</summary>
public class WireNamesTests
{
    private const string AlphaUid = "11111111-1111-1111-1111-111111111111";
    private const string BetaUid = "22222222-2222-2222-2222-222222222222";

    private static Wire Names() => new([
        new TeamKeyRow(1, "Alpha", AlphaUid, "ALP", true, []),
        new TeamKeyRow(2, "Beta", BetaUid, "BET", true, []),
        new TeamKeyRow(3, "Keyless", "33333333-3333-3333-3333-333333333333", "", false, []),
    ]);

    private static JsonNode Parse(string json) => JsonNode.Parse(json)!;

    [Fact]
    public void ATeamId_AndTheTeamLists_BecomeUids()
    {
        var node = Parse("""{"teamId":1,"all":false,"teams":[1,2],"offeredTeams":[2],"rules":[{"id":9,"teamId":2,"team":"Beta"}]}""");
        Names().Rename(node);
        Assert.Equal(AlphaUid, node["teamId"]!.GetValue<string>());
        Assert.Equal([AlphaUid, BetaUid], node["teams"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
        Assert.Equal([BetaUid], node["offeredTeams"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
        var rule = node["rules"]![0]!;
        Assert.Equal(BetaUid, rule["teamId"]!.GetValue<string>());
        Assert.Equal(9, rule["id"]!.GetValue<long>()); // a rule is not one of the named rows
    }

    [Fact]
    public void ARowOfTheTeamsList_KeepsItsNameAndTakesTheUidAsItsId()
    {
        var node = Parse("""{"teams":[{"id":2,"name":"Beta"}]}""");
        Names().Rename(node);
        Assert.Equal(BetaUid, node["teams"]![0]!["id"]!.GetValue<string>());
        Assert.Equal("Beta", node["teams"]![0]!["name"]!.GetValue<string>());
    }

    [Fact]
    public void ADeliverable_TakesTheKeyOfItsTeamByTeamIdOrByName()
    {
        var node = Parse("""{"items":[{"teamId":2,"deliverable":12},{"dispatchedTeam":"Alpha","dispatchedDeliverable":7},{"team":"Beta","deliverable":3}]}""");
        Names().Rename(node);
        Assert.Equal("BET-D12", node["items"]![0]!["deliverable"]!.GetValue<string>());
        Assert.Equal("ALP-D7", node["items"]![1]!["dispatchedDeliverable"]!.GetValue<string>());
        Assert.Equal("BET-D3", node["items"]![2]!["deliverable"]!.GetValue<string>());
    }

    [Fact]
    public void ATeamWithoutAKey_ShowsTheBareNumberAsText_NeverAJsonInteger()
    {
        var node = Parse("""{"teamId":3,"deliverable":5,"seq":9}""");
        Names().Rename(node);
        Assert.Equal("5", node["deliverable"]!.GetValue<string>());
        Assert.Equal("9", node["seq"]!.GetValue<string>());
        Assert.Equal("33333333-3333-3333-3333-333333333333", node["teamId"]!.GetValue<string>());
    }

    [Fact]
    public void CardsRunsAndMessages_TakeTheirKindsLetter()
    {
        var node = Parse("""{"cards":[{"id":14,"team":"Alpha","deliverable":2,"memberState":{"decisionId":88}}],"cardId":14,"team":"Alpha"}""");
        Names().Rename(node);
        var card = node["cards"]![0]!;
        Assert.Equal("ALP-14", card["id"]!.GetValue<string>());
        Assert.Equal("ALP-D2", card["deliverable"]!.GetValue<string>());
        Assert.Equal("ALP-M88", card["memberState"]!["decisionId"]!.GetValue<string>());
        Assert.Equal("ALP-14", node["cardId"]!.GetValue<string>());

        var runs = Parse("""[{"id":31,"teamId":1,"waitsForRunId":30,"coveredBy":{"runId":29},"lastRun":null},{"id":5,"teamId":1}]""");
        Names().Rename(runs, IdentKind.HostTaskRun, IdentKind.HostTaskRun);
        Assert.Equal("ALP-T31", runs[0]!["id"]!.GetValue<string>());
        Assert.Equal("ALP-T30", runs[0]!["waitsForRunId"]!.GetValue<string>());
        Assert.Equal("ALP-T29", runs[0]!["coveredBy"]!["runId"]!.GetValue<string>());
        Assert.Equal("ALP-T5", runs[1]!["id"]!.GetValue<string>());
    }

    [Fact]
    public void ATaskRow_KeepsItsOwnId_AndNamesItsRuns()
    {
        var node = Parse("""{"tasks":[{"id":4,"runningRunId":31,"runningRunIds":[31,32],"queuedRunIds":[33],"lastRun":{"id":30,"teamId":1}}]}""");
        Names().Rename(node, IdentKind.HostTaskRun);
        var task = node["tasks"]![0]!;
        Assert.Equal(4, task["id"]!.GetValue<long>());
        // The task row names no team, so its runs show the bare number as text; the run inside it names its own team.
        Assert.Equal("31", task["runningRunId"]!.GetValue<string>());
        Assert.Equal(["31", "32"], task["runningRunIds"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
        Assert.Equal("ALP-T30", task["lastRun"]!["id"]!.GetValue<string>());
    }

    [Fact]
    public void WhatAnAnswerAlreadyNames_IsLeftAlone()
    {
        var node = Parse("""{"teamId":"already","id":"ALP-D3","deliverable":"ALP-D3"}""");
        Names().Rename(node);
        Assert.Equal("already", node["teamId"]!.GetValue<string>());
        Assert.Equal("ALP-D3", node["deliverable"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("integrations.list", true)]
    [InlineData("integrations.aliases", true)]
    [InlineData("tasks.runs", true)]
    [InlineData("triggers.list", true)]
    [InlineData("scripts.list", true)]
    [InlineData("board.list", true)]
    [InlineData("backlog.item", true)]
    [InlineData("teams.list", false)]
    [InlineData("deliverables.get", true)]
    [InlineData("monitor.snapshot", false)]
    public void TheAreasThatNameTheirAnswersHere_AreExactlyThese(string method, bool applies) =>
        Assert.Equal(applies, Wire.Applies(method));
}
