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
        await TeamHere(m, "Support-Desk", "SUPPX");
        var logged = m.Target.Log.Count;
        var audited = m.Target.Engine.Audit!.Recent(500).Count;

        var answer = await AskName(m, "Support Desk", "suppx");

        Assert.False(answer["keyFree"]!.GetValue<bool>());
        Assert.Equal(audited, m.Target.Engine.Audit!.Recent(500).Count);
        foreach (var text in m.Target.Log.Skip(logged).Concat(m.LinkLog).Append(answer.ToJsonString()))
            foreach (var never in new[] { "Support-Desk", "SUPPX", "suppx" }) Assert.DoesNotContain(never, text);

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

    // ------------------------------------------------------------------ the import

    private static JsonObject ImportMessage(Move m, bool links, JsonNode? name)
    {
        var told = m.Cloud.Told!;
        var message = m.Message("teams.moveImport", ("contentKey", told.ContentKey), ("bytes", told.Bytes), ("parts", told.Parts),
            ("manifestHash", told.ManifestHash), ("goAheadAnyway", true), ("links", links));
        if (name is not null) message["name"] = name;
        return message;
    }

    private static async Task<MoveReady> ReceiveAs(Move m, bool links, string? name)
    {
        var answer = await m.TargetLink.HandleAsync(ImportMessage(m, links, name), Ct);
        Assert.True(answer["ok"]!.GetValue<bool>(), answer.ToJsonString());
        await m.In.WaitAsync(MoveId);
        return m.Cloud.Readies[^1];
    }

    /// <summary>Every file and folder of the new computer, but for the move's own record and the app's empty git settings, which its first use of git writes.</summary>
    private static List<string> FilesHere(Move m) =>
        [.. Directory.EnumerateFileSystemEntries(m.Target.Root, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(m.Target.Root, f))
            .Where(f => !f.Contains("moves-in", StringComparison.Ordinal) && f != "data" && f != Path.Combine("data", "git")
                && f != Path.Combine("data", "git", "empty.gitconfig")).Order(StringComparer.Ordinal)];

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AChosenName_IsTheTeamsNameHere_AndEverythingFollowsIt(bool links)
    {
        var m = await NewMove();
        var key = KeyOfAlpha(m);
        await TeamHere(m, "Alpha", "OTHERS"); // the team's own name is taken, so without the chosen one it could not come
        await Send(m, secrets: false, links);

        var ready = await ReceiveAs(m, links, "  Support\u200B Desk ");

        Assert.True(ready.Ok, string.Join(", ", ready.Failed) + "\n" + m.Target.AllLog);
        Assert.Null(ready.Reason);
        var team = m.Target.Count("SELECT id FROM teams WHERE name = 'Support Desk'");
        using (var c = Db.Open(m.Target.Db.ConnectionString))
        {
            Assert.Equal(key, c.ScalarString("SELECT key FROM teams WHERE id = $t;", ("$t", team)));
            Assert.Equal("support-desk", TeamRepos.BranchPartOf("Support Desk"));
            Assert.Null(c.ScalarString("SELECT branch_name FROM teams WHERE id = $t;", ("$t", team)));
            Assert.True(Directory.Exists(Path.Combine(m.Target.Root, "teams", c.ScalarString("SELECT folder FROM teams WHERE id = $t;", ("$t", team))!)));
        }
        Assert.Equal("Support Desk", RecordOf(m)["team"]!.GetValue<string>());
        Assert.Equal(links ? 6 : 0, Here(m).Rows);

        // Sent again, also with another name: nothing changes.
        var again = await m.TargetLink.HandleAsync(ImportMessage(m, links, "Something else"), Ct);
        Assert.True(again["accepted"]!.GetValue<bool>());
        await m.In.WaitAsync(MoveId);
        Assert.Equal(["Alpha", "Support Desk"], (await m.Target.Engine.TeamsAsync(Ct)).Select(t => t.Name).Order(StringComparer.Ordinal));
        Assert.Single(m.Cloud.Readies);

        // Taken back under that name; the other team of the old name stays.
        Assert.Equal("restored", await m.In.CancelAsync(MoveId, "test", Ct));
        Assert.Equal(["Alpha"], (await m.Target.Engine.TeamsAsync(Ct)).Select(t => t.Name));
        Assert.Equal((1, 0, 0, 0, 0), Here(m));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NoName_ATakenName_GetsTheFreeOneSuggested_AsWithAnOlderCloud(bool links)
    {
        var m = await NewMove();
        var key = KeyOfAlpha(m);
        await TeamHere(m, "Alpha", "OTHERS");
        await Send(m, secrets: false, links);

        var ready = await ReceiveAs(m, links, null);

        Assert.True(ready.Ok, string.Join(", ", ready.Failed) + "\n" + m.Target.AllLog);
        var team = m.Target.Count("SELECT id FROM teams WHERE name = 'Alpha (2)'");
        using var c = Db.Open(m.Target.Db.ConnectionString);
        Assert.Equal(key, c.ScalarString("SELECT key FROM teams WHERE id = $t;", ("$t", team)));
        Assert.Equal(2, m.Target.Count("SELECT count(*) FROM teams"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NoName_ATakenKey_GivesTheTeamANewKey_AsWithAnOlderCloud(bool links)
    {
        var m = await NewMove();
        var key = KeyOfAlpha(m);
        await TeamHere(m, "Quiet corner", key);
        await Send(m, secrets: false, links);

        var ready = await ReceiveAs(m, links, null);

        Assert.True(ready.Ok, string.Join(", ", ready.Failed) + "\n" + m.Target.AllLog);
        using var c = Db.Open(m.Target.Db.ConnectionString);
        var mine = c.ScalarString("SELECT key FROM teams WHERE name = 'Alpha';")!;
        Assert.NotEqual(key, mine, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(key, c.ScalarString("SELECT key FROM teams WHERE name = 'Quiet corner';"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThePresentName_WhenFree_MovesAsIfNoNameWasSent(bool links)
    {
        var m = await NewMove();
        var key = KeyOfAlpha(m);
        await Send(m, secrets: false, links);

        var ready = await ReceiveAs(m, links, "Alpha");

        Assert.True(ready.Ok, string.Join(", ", ready.Failed) + "\n" + m.Target.AllLog);
        using var c = Db.Open(m.Target.Db.ConnectionString);
        Assert.Equal(key, c.ScalarString("SELECT key FROM teams WHERE name = 'Alpha';"));
        Assert.Equal("Alpha", RecordOf(m)["team"]!.GetValue<string>());
    }

    [Fact]
    public async Task ThePresentName_WhenTaken_IsNameTaken_AndNoOtherNameIsMade()
    {
        var m = await NewMove();
        await TeamHere(m, "Alpha", "OTHERS");
        await Send(m, secrets: false);

        var ready = await ReceiveAs(m, true, "Alpha");

        Assert.False(ready.Ok);
        Assert.Equal("name_taken", ready.Reason);
        Assert.Equal(["Alpha"], (await m.Target.Engine.TeamsAsync(Ct)).Select(t => t.Name));
    }

    [Fact]
    public async Task AChosenName_IsOnTheReadyList_AndWhatTheMoveMadeCanBeRemoved()
    {
        var m = await NewMove();
        await Send(m, secrets: false);
        Assert.True((await ReceiveAs(m, true, "Support Desk")).Ok);
        m.In.Activate(MoveId);
        m.Target.Engine.MovesIn = m.In;

        var team = Assert.Single(await m.Target.Engine.TeamsAsync(Ct));
        Assert.Equal("Support Desk", team.Name);
        Assert.NotEmpty(await m.Target.Engine.ReadyChecklistAsync(team.Id, Ct));
        Assert.Equal("Maple", (await m.Target.Engine.MoveNotesAsync(team.Id, Ct))!.From);
        Assert.Contains(m.Target.Engine.Audit!.Recent(50), r => r.Method == "teams.movedIn" && $"{r.Target}".Contains("Support Desk", StringComparison.Ordinal));

        Assert.NotEmpty(m.In.RemovePreview(m.Uid, team.Id).Items);
        m.In.RemoveCreated(m.Uid, team.Id);
        Assert.Equal((1, 0, 0, 0), (Here(m).Teams, Here(m).Apis, Here(m).Mailboxes, Here(m).Connections));
        Assert.Equal("Support Desk", Assert.Single(await m.Target.Engine.TeamsAsync(Ct)).Name);
    }

    [Theory]
    [InlineData("", "name_empty")]
    [InlineData("\u200B", "name_empty")]
    [InlineData("a/b", "name_invalid")]
    [InlineData("81", "name_too_long")]
    [InlineData(null, "bad_request")]
    public async Task AChosenNameThatBreaksARule_RefusesTheMessage_AndNothingStarts(string? name, string code)
    {
        var m = await NewMove();
        await Send(m, secrets: false);

        var answer = await m.TargetLink.HandleAsync(ImportMessage(m, true, name switch { "81" => new string('n', 81), null => 7, _ => name }), Ct);

        Assert.False(answer["ok"]!.GetValue<bool>());
        Assert.Equal(code, answer["reason"]!.GetValue<string>());
        Assert.Equal("none", m.In.StateOf(MoveId));
        Assert.Empty(m.Cloud.Readies);
        Assert.Equal((0, 0, 0, 0, 0), Here(m));
    }

    [Fact]
    public async Task APresentNameOverTheMovesCap_MovesAsItIs_WhenNoNameIsSent()
    {
        var m = await NewMove();
        var name = new string('n', 81);
        await m.Source.Engine.RenameTeamAsync(m.TeamId, name, Ct);
        await Send(m, secrets: false);

        Assert.True((await ReceiveAs(m, true, null)).Ok, m.Target.AllLog);
        Assert.Equal(name, Assert.Single(await m.Target.Engine.TeamsAsync(Ct)).Name);
    }

    // ------------------------------------------------------------------ no name to ask about, from a cloud that says so

    private static async Task<MoveReady> ReceiveKeeping(Move m, bool links, JsonNode? keepsName)
    {
        var message = ImportMessage(m, links, null);
        message["keepsName"] = keepsName;
        var answer = await m.TargetLink.HandleAsync(message, Ct);
        Assert.True(answer["ok"]!.GetValue<bool>(), answer.ToJsonString());
        await m.In.WaitAsync(MoveId);
        return m.Cloud.Readies[^1];
    }

    [Theory]
    [InlineData(true, "name", "name_taken")]
    [InlineData(false, "name", "name_taken")]
    [InlineData(true, "key", "key_taken")]
    [InlineData(false, "key", "key_taken")]
    public async Task KeepsName_WithATakenNameOrKey_IsRefused_AndNoOtherOneIsMade(bool links, string what, string code)
    {
        var m = await NewMove();
        var name = new string('n', 81);
        await m.Source.Engine.RenameTeamAsync(m.TeamId, name, Ct);
        var other = await TeamHere(m, "Quiet corner", "OTHERK");
        Take(m, other, what, name, KeyOfAlpha(m));
        await Send(m, secrets: false, links);

        var ready = await ReceiveKeeping(m, links, true);

        Assert.False(ready.Ok);
        Assert.Equal([code], ready.Failed);
        Assert.Equal(code, ready.Reason);
        Assert.Equal((1, 0, 0, 0, 0), Here(m));
        Assert.Equal(other, m.Target.Count("SELECT id FROM teams"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task KeepsName_WithAFreeNameOverTheCap_MovesItAsItIs_WithItsKey(bool links)
    {
        var m = await NewMove();
        var name = new string('n', 81);
        await m.Source.Engine.RenameTeamAsync(m.TeamId, name, Ct);
        var key = KeyOfAlpha(m);
        await TeamHere(m, "Quiet corner", "OTHERK");
        await Send(m, secrets: false, links);

        Assert.True((await ReceiveKeeping(m, links, true)).Ok, m.Target.AllLog);

        using var c = Db.Open(m.Target.Db.ConnectionString);
        Assert.Equal(key, c.ScalarString("SELECT key FROM teams WHERE name = $n;", ("$n", name)));
        Assert.Equal(2, Here(m).Teams);
    }

    [Theory]
    [InlineData("false")]
    [InlineData("null")]
    [InlineData("\"true\"")]
    [InlineData("1")]
    public async Task KeepsNameThatIsNotTrue_IsAsFromAnOlderCloud(string keepsName)
    {
        var m = await NewMove();
        await TeamHere(m, "Alpha", "OTHERS");
        await Send(m, secrets: false);

        Assert.True((await ReceiveKeeping(m, true, JsonNode.Parse(keepsName))).Ok, m.Target.AllLog);
        Assert.Equal(["Alpha", "Alpha (2)"], (await m.Target.Engine.TeamsAsync(Ct)).Select(t => t.Name).Order(StringComparer.Ordinal));
    }

    /// <summary>What takes the place of the moved team here: its name, its branch part, its key, or its key as an old key.</summary>
    private static void Take(Move m, long other, string what, string name, string key)
    {
        if (what == "name") m.Target.Sql("UPDATE teams SET name = $n WHERE id = $t", ("$n", name.ToUpperInvariant()), ("$t", other));
        else if (what == "part") m.Target.Sql("UPDATE teams SET name = $n WHERE id = $t", ("$n", name.Replace(' ', '-')), ("$t", other));
        else if (what == "key") m.Target.Sql("UPDATE teams SET key = $k WHERE id = $t", ("$k", key), ("$t", other));
        else m.Target.Sql("INSERT INTO team_key_aliases (key, team_id, retired_at) VALUES ($k, $t, 't')", ("$k", key), ("$t", other));
    }

    /// <summary><c>before</c>: before the move asks. <c>checking</c>: after its first look, as the import begins. <c>merging</c>: after the import's own look, just before it writes.</summary>
    [Theory]
    [InlineData("name", "before", true)]
    [InlineData("name", "before", false)]
    [InlineData("name", "checking", true)]
    [InlineData("name", "checking", false)]
    [InlineData("name", "merging", true)]
    [InlineData("name", "merging", false)]
    [InlineData("part", "before", true)]
    [InlineData("part", "merging", false)]
    [InlineData("key", "before", true)]
    [InlineData("key", "before", false)]
    [InlineData("key", "checking", true)]
    [InlineData("key", "checking", false)]
    [InlineData("key", "merging", true)]
    [InlineData("key", "merging", false)]
    [InlineData("oldKey", "before", false)]
    [InlineData("oldKey", "merging", true)]
    public async Task ATakenNameOrKey_StopsTheMove_LeavesNothingBehind_AndTellsNoKeyAndNoOtherName(string what, string when, bool links)
    {
        const string chosen = "Support Desk";
        var m = await NewMove();
        await m.Source.Engine.SetTeamKeyAsync(m.TeamId, "MOVINGK", Ct);
        var other = await TeamHere(m, "Quiet corner", "OTHERK");
        await Send(m, secrets: false, links);
        if (when == "before") Take(m, other, what, chosen, "MOVINGK");
        var taken = when == "before" ? 1 : 0;
        m.Target.Engine.PackageProgressChanged += p =>
        {
            if (p.Op != "import" || p.Step != when || taken > 0) return;
            taken++;
            Take(m, other, what, chosen, "MOVINGK");
        };
        var files = FilesHere(m);
        var logged = m.Target.Log.Count;
        var linked = m.LinkLog.Count;
        var audited = m.Target.Engine.Audit!.Recent(500).Count;

        var ready = await ReceiveAs(m, links, chosen);

        var code = what is "name" or "part" ? "name_taken" : "key_taken";
        Assert.Equal(1, taken);
        Assert.False(ready.Ok);
        Assert.Equal([code], ready.Failed);
        Assert.Equal(code, ready.Reason);
        Assert.Equal("failed", m.In.StateOf(MoveId));
        Assert.Equal((1, 0, 0, 0, 0), Here(m));
        Assert.Equal(other, m.Target.Count("SELECT id FROM teams"));
        Assert.Equal(string.Join("\n", files), string.Join("\n", FilesHere(m)));

        var audit = m.Target.Engine.Audit!.Recent(500);
        var texts = m.Target.Log.Skip(logged).Concat(m.LinkLog.Skip(linked)).Concat(audit.Take(audit.Count - audited).Select(r => $"{r.Method} {r.Target} {r.Outcome}"))
            .Append(ready.ToString()).Append(File.ReadAllText(RecordFile(m))).ToList();
        Assert.Contains(texts, t => t.Contains("teams.moveFailed", StringComparison.Ordinal) && t.Contains($"({code})", StringComparison.Ordinal));
        foreach (var never in new[] { "MOVINGK", "OTHERK", "Quiet corner", "SUPPORT DESK", "Support-Desk" })
            Assert.DoesNotContain(texts, t => t.Contains(never, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FromAnOlderSite_WithNoNameAnywhere_AFreeNameAndKeyArriveAsTheyAre(bool links)
    {
        var m = await NewMove();
        var key = KeyOfAlpha(m);
        await TeamHere(m, "Quiet corner", "OTHERK");
        await Send(m, secrets: false, links);

        Assert.True((await ReceiveAs(m, links, null)).Ok, m.Target.AllLog);

        using var c = Db.Open(m.Target.Db.ConnectionString);
        Assert.Equal(key, c.ScalarString("SELECT key FROM teams WHERE name = 'Alpha';"));
        Assert.Equal(2, Here(m).Teams);
    }

    [Fact]
    public async Task AFileImport_WithATakenKey_StillGivesANewOne_AndWithATakenNameStillSuggestsOne()
    {
        var m = await NewMove();
        var key = KeyOfAlpha(m);
        var other = await TeamHere(m, "Quiet corner", "OTHERK");
        await Send(m, secrets: false);
        var file = Path.Combine(_dir, "file.zip");
        await File.WriteAllBytesAsync(file, PackageBytes(m), Ct);

        Take(m, other, "name", "Alpha", key);
        var preview = await m.Target.Engine.ImportPreviewAsync(file, null, Ct);
        Assert.Equal((false, "Alpha (2)"), (preview.CanImport, preview.SuggestedName));
        Assert.Contains(preview.Issues, i => i is { Code: "name_taken", Blocking: true } && i.Message.Contains("'Alpha'", StringComparison.Ordinal));

        // Its key is taken as the import writes: a file gives the team a new one, as when it was taken before.
        Take(m, other, "key", "", key);
        var before = await m.Target.Engine.ImportPreviewAsync(file, "Alpha (2)", Ct);
        Assert.True(before.CanImport);
        Assert.Contains(before.Issues, i => i is { Code: "key_taken", Blocking: false } && i.Message.Contains(key, StringComparison.Ordinal));
        var result = await m.Target.Engine.ImportTeamAsync(file, "Alpha (2)", Ct, goAheadAnyway: true);
        Assert.Equal("Alpha (2)", result.Name);
        Assert.Equal(before.FinalKey, result.Key);
        Assert.NotEqual(key, result.Key, StringComparer.OrdinalIgnoreCase);
    }
}
