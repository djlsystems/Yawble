using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Storage;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

/// <summary>The name and the key of the moved team on the new computer: what the preview answers, and what the import takes.</summary>
public partial class TeamMoveCreatesTests
{
    /// <summary>A team that is on the new computer already, with a key of its own.</summary>
    private static async Task<long> TeamHere(Move m, string name, string key)
    {
        var id = await m.Target.Engine.CreateTeamAsync(name, ct: Ct);
        await m.Target.Engine.SetTeamKeyAsync(id, key, Ct);
        // The key it was made with is not one of its old keys: only what a test says is held here.
        m.Target.Sql("DELETE FROM team_key_aliases WHERE team_id = $t", ("$t", id));
        return id;
    }

    private static string KeyOfAlpha(Move m)
    {
        using var c = Db.Open(m.Source.Db.ConnectionString);
        return c.ScalarString("SELECT key FROM teams WHERE id = $t;", ("$t", m.TeamId))!;
    }

    private static Task<JsonObject> AskName(Move m, JsonNode? name, string? key = null) =>
        m.ToTarget("teams.movePreview", ("role", "target"), ("teamKey", key ?? ""), ("name", name));

    private static JsonObject NameIn(JsonObject answer)
    {
        Assert.True(answer["ok"]!.GetValue<bool>(), answer.ToJsonString());
        return answer["name"]!.AsObject();
    }

    [Theory]
    [InlineData("", "", "name_empty")]
    [InlineData(" \u200B\t ", "", "name_empty")]
    [InlineData("Sales/East", "Sales/East", "name_invalid")]
    [InlineData("Free", "Free", null)]
    [InlineData("  Free\u200B \uFEFF team ", "Free team", null)]
    [InlineData("support  DESK", "support DESK", "name_taken")]
    [InlineData("Support\u200BDesk", "Support Desk", "name_taken")]
    public async Task ThePreview_SaysOfAName_WhetherItIsFree(string sent, string asked, string? code)
    {
        var m = await NewMove();
        await TeamHere(m, "Support Desk", "SUPP");

        var name = NameIn(await AskName(m, sent));

        Assert.Equal(asked, name["asked"]!.GetValue<string>());
        Assert.Equal(code is null, name["free"]!.GetValue<bool>());
        Assert.Equal(code, name["code"]?.GetValue<string>());
        Assert.Equal(code == "name_taken" ? asked + " (2)" : null, name["suggestion"]?.GetValue<string>());
        Assert.Null(name["text"]);
    }

    [Fact]
    public async Task ThePreview_HoldsANameToEightyCharacters_AndASuggestionToo()
    {
        var m = await NewMove();
        var full = new string('n', 80);
        Assert.True(NameIn(await AskName(m, full))["free"]!.GetValue<bool>());
        // Counted in its normal form.
        Assert.True(NameIn(await AskName(m, "  " + full + "  "))["free"]!.GetValue<bool>());

        var over = NameIn(await AskName(m, full + "n"));
        Assert.Equal("name_too_long", over["code"]!.GetValue<string>());
        Assert.Equal(full, over["asked"]!.GetValue<string>());
        Assert.Null(over["suggestion"]);
        // A character of two halves is not cut through.
        Assert.Equal(new string('n', 79), NameIn(await AskName(m, new string('n', 79) + "\U0001F600"))["asked"]!.GetValue<string>());

        await TeamHere(m, new string('a', 76), "AAA");
        Assert.Equal(new string('a', 76) + " (2)", NameIn(await AskName(m, new string('a', 76)))["suggestion"]!.GetValue<string>());
        await TeamHere(m, new string('b', 77), "BBB");
        var none = NameIn(await AskName(m, new string('b', 77)));
        Assert.Equal("name_taken", none["code"]!.GetValue<string>());
        Assert.Null(none["suggestion"]);
    }

    [Fact]
    public async Task ThePreview_RefusesANameForItsBranchPart_WithASentenceThatNamesNoOtherTeam()
    {
        var m = await NewMove();
        await TeamHere(m, "Support-Desk", "SUPP");

        var answer = await AskName(m, "Support Desk");

        var name = NameIn(answer);
        Assert.Equal("name_taken", name["code"]!.GetValue<string>());
        Assert.Equal("Support Desk (2)", name["suggestion"]!.GetValue<string>());
        Assert.InRange(name["text"]!.GetValue<string>().Length, 1, 300);
        Assert.Contains("'Support Desk'", name["text"]!.GetValue<string>());
        Assert.DoesNotContain("Support-Desk", answer.ToJsonString());
        Assert.InRange(TeamMoveName.Check(new string('n', 79) + "-", [new string('n', 79)]).Text!.Length, 1, 300);
    }

    [Fact]
    public void ASuggestion_PassesOverTakenNamesAndBranchParts_AndStopsAfterTwentyTries()
    {
        // "Web (2)" is a name here in other letters, and "web-3" has the branch part of "Web (3)".
        Assert.Equal("Web (4)", TeamMoveName.Check("Web", ["Web", "WEB (2)", "web-3"]).Suggestion);
        var taken = Enumerable.Range(2, 19).Select(n => $"Web ({n})").Append("Web").ToList();
        Assert.Equal("Web (21)", TeamMoveName.Check("Web", taken).Suggestion);
        var none = TeamMoveName.Check("Web", [.. taken, "Web (21)"]);
        Assert.Equal(("name_taken", null), (none.Code, none.Suggestion));
    }

    [Fact]
    public async Task ThePreview_AnswersNoName_WhenNoneWasSent_OrNoneThatCanBeRead()
    {
        var m = await NewMove();
        var without = await m.ToTarget("teams.movePreview", ("role", "target"), ("teamKey", ""));
        Assert.True(without["ok"]!.GetValue<bool>());
        Assert.False(without.ContainsKey("name"));
        Assert.True(without["keyFree"]!.GetValue<bool>());
        foreach (var odd in new[] { "null", "7", "{}", "\"\\ud800\"" })
        {
            var message = JsonNode.Parse($$"""{"type":"teams.movePreview","id":"r1","role":"target","teamUid":"{{m.Uid}}","name":{{odd}}}""")!.AsObject();
            var answer = await m.TargetLink.HandleAsync(message, Ct);
            Assert.True(answer["ok"]!.GetValue<bool>());
            Assert.False(answer.ContainsKey("name"), odd);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ThePreview_CountsAKeyOfAnotherTeam_AsItsKeyOrAnOldOne_InAnyLetterCase(bool old)
    {
        var m = await NewMove();
        Assert.True((await AskName(m, null, "OPSX"))["keyFree"]!.GetValue<bool>());
        var other = await TeamHere(m, "Operations", "OPSX");
        if (old) await m.Target.Engine.SetTeamKeyAsync(other, "NEWER", Ct);

        foreach (var key in new[] { "OPSX", "opsx" })
        {
            var answer = await AskName(m, "Alpha", key);
            Assert.False(answer["keyFree"]!.GetValue<bool>());
            Assert.False(answer["uidPresent"]!.GetValue<bool>());
            Assert.True(NameIn(answer)["free"]!.GetValue<bool>());
            foreach (var secret in new[] { "Operations", "OPSX", "opsx", "NEWER" }) Assert.DoesNotContain(secret, answer.ToJsonString());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheTeamsOwnCopyHere_TakesNeitherItsKeyNorItsName_AndTheMoveSaysUidOnTarget(bool archived)
    {
        var m = await NewMove();
        var key = KeyOfAlpha(m);
        await Send(m, secrets: false);
        var file = Path.Combine(_dir, "own.zip");
        await File.WriteAllBytesAsync(file, PackageBytes(m), Ct);
        var here = await m.Target.Engine.ImportTeamAsync(file, null, Ct, goAheadAnyway: true);
        // The copy here has the moving team's key as an old one, and another now.
        await m.Target.Engine.SetTeamKeyAsync(here.TeamId, "OWNCOPY", Ct);
        if (archived) m.Target.Sql("UPDATE teams SET archived_at = 't' WHERE id = $t", ("$t", here.TeamId));

        foreach (var held in new[] { key, "OWNCOPY" })
        {
            var answer = await AskName(m, "Alpha", held);
            Assert.True(answer["uidPresent"]!.GetValue<bool>());
            Assert.True(answer["keyFree"]!.GetValue<bool>());
            Assert.True(NameIn(answer)["free"]!.GetValue<bool>());
        }
        Assert.True(NameIn(await AskName(m, "alpha!"))["free"]!.GetValue<bool>()); // its branch part is its own too

        var ready = await Receive(m);
        Assert.Equal(["uid_on_target"], ready!.Failed);
        Assert.Null(ready.Reason);
        Assert.Equal(1, Here(m).Teams);
    }
}
