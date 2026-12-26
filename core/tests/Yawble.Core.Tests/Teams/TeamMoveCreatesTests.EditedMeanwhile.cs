using Xunit;
using Yawble.Core.Connections;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The first undo of a move that comes after time has passed (a stop cut it off, or the cloud no longer knows it): the team goes, what the person edited
/// in between stays, also when the move is sent again.
/// </summary>
public partial class TeamMoveCreatesTests
{
    private const string EditedUrl = "https://edited.example";

    private static void EditTwilio(Move m) => m.Target.Sql($"UPDATE apis SET base_url = '{EditedUrl}' WHERE name = 'Twilio'");

    /// <summary>The edited API is here with its Connection and that Connection's token, and nothing of the moved team is on it.</summary>
    private static void AssertTwilioKept(Move m, string? token)
    {
        Assert.Equal(1, m.Target.Count($"SELECT count(*) FROM apis a JOIN connections k ON k.id = a.connection_id WHERE a.name = 'Twilio' AND a.base_url = '{EditedUrl}' AND k.name = 'Twilio account'"));
        Assert.Equal(token, m.Target.SecretOf("Twilio account", "token"));
        foreach (var table in new[] { "api_teams", "api_rules" })
            Assert.Equal(0, m.Target.Count($"SELECT count(*) FROM {table} WHERE api_id = (SELECT id FROM apis WHERE name = 'Twilio')"));
        Assert.Contains(m.Target.Log, l => l.Contains(MoveId, StringComparison.Ordinal) && l.Contains("Twilio: changed since the move: kept", StringComparison.Ordinal));
        Assert.Contains(Audited(m.Target, "teams.moveTakenBack"),
            a => a.Outcome.StartsWith("kept: Twilio (it was changed since the move), Twilio account (something else uses it)", StringComparison.Ordinal));
        AssertNoValue(m.Target.AllLog);
    }

    /// <summary>This engine has no repositories, so its delete of a team leaves the folder, which the app's removes.</summary>
    private static void RemoveTeamFolder(Move m) => TestFiles.DeleteTree(Path.Combine(m.Target.Root, "teams"));

    [Theory]
    [InlineData("importing", true, false)]
    [InlineData("staged", false, false)]
    [InlineData("importing", true, true)]
    [InlineData("staged", false, true)]
    public async Task AnApiEditedBeforeTheFirstUndoAtAConnect_IsKept_AndTheTeamAndTheRestGo(string state, bool cloudKnows, bool resumed)
    {
        var m = await Arrived();
        m.Target.Sql("INSERT INTO api_rules (api_id, team_id, pattern, decision, created_at) SELECT a.id, t.id, 'get*', 'allow', 'x' FROM apis a, teams t WHERE a.name = 'Twilio'");
        EditTwilio(m);
        // Whether the team is still in the pause of the move is not asked at a first undo: it goes all the same.
        if (resumed) await m.Target.Engine.ResumeTeamAsync("Alpha", Ct);
        ChangeRecord(m, r => r["state"] = state);
        Restart(m);

        var sent = await Connect(m, cloudKnows ? [MoveId] : []);

        Assert.Contains(sent, o => o["type"]!.GetValue<string>() == "move.ready" && !o["ok"]!.GetValue<bool>());
        Assert.Equal("restored", m.In.StateOf(MoveId));
        Assert.Equal((0, 1, 0, 1, 0), Here(m));
        AssertTwilioKept(m, TwilioToken);

        // It is the person's now: the next connect does not come back to it.
        await Connect(m);
        Assert.Equal((0, 1, 0, 1, 0), Here(m));
    }

    [Fact]
    public async Task AMoveSentAgainAfterAStop_KeepsAnEditedApi_AndMakesItsOwnBesideIt()
    {
        var m = await NewMove();
        await Send(m, secrets: false);
        Assert.True((await Receive(m))!.Ok);
        EditTwilio(m);
        // The person typed the token too.
        var account = m.Target.Connections.List().Single(c => c.Name == "Twilio account");
        m.Target.Connections.Save(account.Id, account.Name, [new ConnectionField("region", "Region", false, "us"), new ConnectionField("token", "Token", true, null)],
            new Dictionary<string, string> { ["token"] = TokenHere });
        ChangeRecord(m, r => r["state"] = "importing");
        Restart(m);
        var takenBack = false;
        m.Cloud.OnProgress = (state, done) =>
        {
            if (state != "downloading" || done != 0) return;
            takenBack = true;
            Assert.Equal((0, 1, 0, 1, 0), Here(m));
            RemoveTeamFolder(m);
        };

        var ready = await Receive(m);

        Assert.True(ready!.Ok, string.Join(", ", ready.Failed) + "\n" + m.Target.AllLog);
        Assert.True(takenBack);
        Assert.Equal((1, 3, 1, 4, 6), Here(m));
        AssertTwilioKept(m, TokenHere);
        AssertMadeBeside(m, null);

        // The cancel takes back what this import made, and not what was kept before it.
        Assert.Equal("restored", await m.In.CancelAsync(MoveId, "test", Ct));
        Assert.Equal((0, 1, 0, 1, 0), Here(m));
        AssertTwilioKept(m, TokenHere);
    }

    /// <summary>The API the move made beside the kept one, with a Connection of its own; the team's script reaches this one.</summary>
    private static void AssertMadeBeside(Move m, string? token)
    {
        Assert.Equal(1, m.Target.Count("SELECT count(*) FROM apis a JOIN connections k ON k.id = a.connection_id WHERE a.name = 'Twilio 2' AND a.base_url LIKE 'https://api.twilio.example%' AND k.name = 'Twilio account (2)'"));
        Assert.Equal(token, m.Target.SecretOf("Twilio account (2)", "token"));
        Assert.Equal("api:Twilio 2", m.Target.Integrations.ScriptNameFor(m.Target.Count("SELECT id FROM teams"), "Twilio").Name);
    }

    [Fact]
    public async Task AMoveWithSecretsSentAgainAfterAStop_FailsWithoutItsKey_AndTheUndoAtOnceLeavesTheKeptApi()
    {
        var m = await Arrived();
        EditTwilio(m);
        ChangeRecord(m, r => r["state"] = "importing");
        Restart(m);
        m.Cloud.OnProgress = (state, done) => { if (state == "downloading" && done == 0) RemoveTeamFolder(m); };

        // The key that opens the secrets lived in the memory of the process that stopped.
        Assert.False((await Receive(m))!.Ok);

        Assert.Equal("failed", m.In.StateOf(MoveId));
        Assert.Equal((0, 1, 0, 1, 0), Here(m));
        AssertTwilioKept(m, TwilioToken);
    }

    [Fact]
    public async Task ANewMoveWithSecrets_AfterAnEditedApiWasKept_WritesThemOnlyIntoItsOwnConnection()
    {
        var m = await Arrived();
        EditTwilio(m);
        var account = m.Target.Connections.List().Single(c => c.Name == "Twilio account");
        m.Target.Connections.Save(account.Id, account.Name, [new ConnectionField("region", "Region", false, "us"), new ConnectionField("token", "Token", true, null)],
            new Dictionary<string, string> { ["token"] = TokenHere });
        ChangeRecord(m, r => r["state"] = "importing");
        Restart(m);
        await Connect(m, MoveId);
        Assert.Equal((0, 1, 0, 1, 0), Here(m));
        RemoveTeamFolder(m);
        // A new move of the same team: neither computer has a record of it yet.
        await m.Out.CancelAsync(MoveId, "test", Ct);
        File.Delete(Path.Combine(m.Source.Root, "data", "moves", MoveId + ".json"));
        File.Delete(RecordFile(m));

        await Send(m, secrets: true);
        var ready = await Receive(m);

        Assert.True(ready!.Ok, string.Join(", ", ready.Failed) + "\n" + m.Target.AllLog);
        Assert.Equal((1, 3, 1, 4, 6), Here(m));
        AssertTwilioKept(m, TokenHere);
        AssertMadeBeside(m, TwilioToken);
    }
}
