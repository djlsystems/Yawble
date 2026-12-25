using Xunit;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

/// <summary>An undo that failed and is finished at a later connect: what the person edited in between is theirs and stays; the undo at once asks nothing.</summary>
public partial class TeamMoveCreatesTests
{
    /// <summary>A cancelled move whose team went but whose APIs (and so the Connections behind them) could not be removed.</summary>
    private async Task<Move> EntriesLeft()
    {
        var m = await Arrived();
        m.Target.Sql("CREATE TRIGGER stuck BEFORE DELETE ON apis BEGIN SELECT RAISE(ABORT, 'stuck on purpose'); END");
        Assert.Equal("restored", await m.In.CancelAsync(MoveId, "test", Ct));
        Assert.Equal((0, 2), (Here(m).Teams, Here(m).Apis));
        m.Target.Sql("DROP TRIGGER stuck");
        return m;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnApiEditedAfterAFailedUndo_IsKeptWithItsConnectionAndSecret_AndNamed_AndTheRestGoes(bool teamLeft)
    {
        Move m;
        if (teamLeft) { (m, _, _) = await Left(); CanDelete(m); }
        else m = await EntriesLeft();
        m.Target.Sql("UPDATE apis SET base_url = 'https://edited.example' WHERE name = 'Twilio'");
        Restart(m);

        await Connect(m);

        Assert.Equal((0, 1, 0, 1, 0), Here(m));
        Assert.Equal(1, m.Target.Count("SELECT count(*) FROM apis a JOIN connections k ON k.id = a.connection_id WHERE a.base_url = 'https://edited.example' AND k.name = 'Twilio account'"));
        Assert.Equal(TwilioToken, m.Target.SecretOf("Twilio account", "token"));
        Assert.Contains(m.Target.Log, l => l.Contains(MoveId, StringComparison.Ordinal) && l.Contains("Twilio: changed since the move: kept", StringComparison.Ordinal));
        Assert.Contains(m.Target.Log, l => l.Contains(MoveId, StringComparison.Ordinal) && l.Contains("Twilio account: something else uses it: kept", StringComparison.Ordinal));
        const string said = "kept: Twilio (it was changed since the move), Twilio account (something else uses it)";
        Assert.Single(Audited(m.Target, "teams.moveTakenBack"), a => a.Outcome.StartsWith(said, StringComparison.Ordinal));
        AssertNoValue(m.Target.AllLog);

        // It is the person's now: the next connect does not come back to it.
        await Connect(m);
        Assert.Equal((0, 1, 0, 1, 0), Here(m));
        Assert.Single(Audited(m.Target, "teams.moveTakenBack"), a => a.Outcome.StartsWith(said, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AConnectionEditedAfterAFailedUndo_IsKeptWithItsSecret_WhileTheApiThatUsedItGoes()
    {
        var m = await EntriesLeft();
        m.Target.Sql("UPDATE connections SET name = 'My account' WHERE name = 'Twilio account'");

        await Connect(m);

        Assert.Equal((0, 0, 0, 1, 0), Here(m));
        Assert.Equal(TwilioToken, m.Target.SecretOf("My account", "token"));
        Assert.Contains(Audited(m.Target, "teams.moveTakenBack"), a => a.Outcome.StartsWith("kept: Twilio account (it was changed since the move); removed: ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheUndoAtOnceAfterAFailedImport_RemovesAnEditedEntryToo()
    {
        var m = await NewMove();
        await Send(m, secrets: true);
        m.Cloud.OnProgress = (state, _) =>
        {
            if (state != "verifying") return;
            m.Target.Sql("UPDATE apis SET base_url = 'https://edited.example' WHERE name = 'Twilio'");
            m.Target.Sql("UPDATE connections SET made_by_move = NULL");
            throw new InvalidOperationException("stopped on purpose");
        };
        Assert.False((await Receive(m))!.Ok);
        Assert.Equal("failed", m.In.StateOf(MoveId));
        Assert.Equal((0, 0, 0, 0, 0), Here(m));
    }

    [Fact]
    public async Task TheCloudsCancel_KeepsAnEditedEntry_WithItsConnectionAndSecret()
    {
        var m = await Arrived();
        EditTwilio(m);
        Assert.Equal("restored", await m.In.CancelAsync(MoveId, "test", Ct));
        Assert.Equal((0, 1, 0, 1, 0), Here(m));
        AssertTwilioKept(m, TwilioToken);
    }
}
