using Xunit;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

/// <summary>A team the person deleted and brought here again in another way while its move is still open: it is theirs, whatever happens to the move.</summary>
public partial class TeamMoveCreatesTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ATeamBroughtHereAgainByHand_IsKeptWhenTheMoveIsTakenBack_AndTheMovesOwnEntriesGo(bool restart, bool sameId)
    {
        var m = await Arrived();
        if (restart)
        {
            ChangeRecord(m, r => r["state"] = "importing");
            Restart(m);
        }
        m.Target.Engine.MovesIn = m.In;
        var first = m.Target.Count("SELECT id FROM teams");
        var file = Path.Combine(_dir, "again.yawble-team");
        await m.Source.Engine.ExportTeamAsync(m.TeamId, file, Ct, ExportOptions.Essentials);

        await m.Target.Engine.DeleteTeamAsync("Alpha", Ct);
        TestFiles.DeleteTree(Path.Combine(m.Target.Root, "teams"));
        // An import counts its ids on from the highest one here: another team in between gives the second one another id.
        if (!sameId)
        {
            await m.Target.Engine.CreateTeamAsync("Beta", ct: Ct);
            await m.Target.Engine.CreateTeamAsync("Gamma", ct: Ct);
        }
        var again = (await m.Target.Engine.ImportTeamAsync(file, null, Ct, goAheadAnyway: true)).TeamId;
        Assert.Equal(sameId, again == first);
        // It uses one of the entries by now; its use counts as any other team's.
        m.Target.Sql("INSERT INTO api_teams (api_id, team_id) SELECT id, $t FROM apis WHERE name = 'Twilio'", ("$t", again));

        if (restart) await Connect(m);
        else Assert.Equal("restored", await m.In.CancelAsync(MoveId, "test", Ct));

        Assert.Equal("restored", m.In.StateOf(MoveId));
        Assert.Equal(1, m.Target.Count("SELECT count(*) FROM teams WHERE id = $t AND name = 'Alpha'", ("$t", again)));
        Assert.Equal((sameId ? 1 : 3, 1, 0, 1, 0), Here(m));
        Assert.Equal(TwilioToken, m.Target.SecretOf("Twilio account", "token"));
        Assert.Contains(m.Target.Log, l => l.Contains(MoveId, StringComparison.Ordinal) && l.Contains("kept", StringComparison.Ordinal) && l.Contains("Alpha", StringComparison.Ordinal));

        // The next connect does not come back to it.
        await Connect(m);
        Assert.Equal((sameId ? 1 : 3, 1, 0, 1, 0), Here(m));
    }
}
