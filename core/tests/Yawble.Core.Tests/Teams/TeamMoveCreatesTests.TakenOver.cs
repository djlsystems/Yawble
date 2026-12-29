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
        // An import counts its ids on from the highest one any team here ever had, so the second one gets another id. A team brought back
        // before that was so can still have the same one: the count is taken back for it.
        if (sameId) m.Target.Sql("UPDATE sqlite_sequence SET seq = 0 WHERE name = 'teams'");
        else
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

    // ------------------------------------------------------------------ a dismiss while the move is open

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ADismissForAStagedTeam_ChangesNothing_ACancelTakesItBack_AndAnActivatedOneHasItsNotesItsCodeAndRemove(bool atTheWindow, bool cancelled)
    {
        var m = await Arrived();
        m.Target.Engine.MovesIn = m.In;
        var rpc = WindowOf(m.Target);
        var team = m.Target.Count("SELECT id FROM teams");
        var before = File.ReadAllText(RecordFile(m));

        // Not at the window: the code is kept, as for a cloud viewer.
        await Call(rpc, "teams.moveNotesDismiss", team, atTheWindow ? null : new Yawble.Core.Provenance.Actor(Yawble.Core.Provenance.Actor.Concierge, "ann"));

        Assert.Equal(before, File.ReadAllText(RecordFile(m)));
        Assert.Equal(6, Here(m).Rows);
        if (cancelled)
        {
            Assert.Equal("restored", await m.In.CancelAsync(MoveId, "test", Ct));
            Assert.Equal((0, 0, 0, 0, 0), Here(m));
            return;
        }
        m.In.Activate(MoveId);
        Assert.NotNull(await Code(rpc, team));
        Assert.NotEmpty((await Call(rpc, "teams.readyChecklist", team))["moveNotes"]!["lines"]!.AsArray());
        Assert.Equal(6, (await Call(rpc, PreviewCall, team))["items"]!.AsArray().Count);
    }

    // ------------------------------------------------------------------ a team an undo could not remove

    private const string NoDelete = "CREATE TRIGGER stuck BEFORE DELETE ON teams BEGIN SELECT RAISE(ABORT, 'stuck on purpose'); END; "
        + "CREATE TRIGGER stuck2 BEFORE DELETE ON apis BEGIN SELECT RAISE(ABORT, 'stuck on purpose'); END";

    /// <summary>A cancelled move whose team and APIs could not be removed; the database still refuses it.</summary>
    private async Task<(Move M, long Team, string? LeftPausedAt)> Left(Func<Move, Task>? before = null)
    {
        _targetClock = new FixedClock(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        var m = await Arrived();
        if (before is not null) await before(m);
        m.Target.Sql(NoDelete);
        Assert.Equal("restored", await m.In.CancelAsync(MoveId, "test", Ct));
        Assert.True(RecordOf(m)["teamLeft"]!.GetValue<bool>());
        return (m, m.Target.Count("SELECT id FROM teams"), RecordOf(m)["leftPausedAt"]?.GetValue<string>());
    }

    private static void CanDelete(Move m) => m.Target.Sql("DROP TRIGGER stuck; DROP TRIGGER stuck2");

    [Theory]
    [InlineData("resumed and paused again")]
    [InlineData("archived")]
    [InlineData("archived and unarchived")]
    [InlineData("no value in the record")]
    [InlineData("it ran at the first try")]
    public async Task ATeamLeftByAFailedUndo_IsKeptLater_WhenItIsNotInThatVeryPauseAnyMore(string what)
    {
        var (m, team, leftPausedAt) = await Left(what == "it ran at the first try" ? x => x.Target.Engine.ResumeTeamAsync("Alpha", Ct) : null);
        CanDelete(m);
        var engine = m.Target.Engine;
        void Later() => _targetClock!.Now += TimeSpan.FromMinutes(5);
        if (what == "it ran at the first try") Assert.Null(leftPausedAt);
        else Assert.False(string.IsNullOrEmpty(leftPausedAt));
        Later();
        switch (what)
        {
            case "resumed and paused again":
                await engine.ResumeTeamAsync("Alpha", Ct);
                Later();
                await engine.PauseTeamAsync("Alpha", Ct);
                break;
            case "archived":
                await engine.ArchiveTeamAsync("Alpha", Ct);
                break;
            case "archived and unarchived":
                await engine.ArchiveTeamAsync("Alpha", Ct);
                Later();
                await engine.UnarchiveTeamAsync("Alpha", Ct);
                break;
            case "no value in the record":
                ChangeRecord(m, r => r.Remove("leftPausedAt"));
                break;
            default:
                await engine.PauseTeamAsync("Alpha", Ct);
                break;
        }
        // It uses one of the entries.
        m.Target.Sql("INSERT OR IGNORE INTO api_teams (api_id, team_id) SELECT id, $t FROM apis WHERE name = 'Twilio'", ("$t", team));

        await Connect(m);

        Assert.Equal((1, 1, 0, 1, 0), Here(m));
        Assert.Equal(TwilioToken, m.Target.SecretOf("Twilio account", "token"));
        Assert.False(RecordOf(m)["teamLeft"]!.GetValue<bool>());
        Assert.Null(RecordOf(m)["leftPausedAt"]);
        await Connect(m);
        Assert.Equal((1, 1, 0, 1, 0), Here(m));
    }

    [Fact]
    public async Task ATeamLeftByAFailedUndo_AndUntouched_IsDeletedLater_AlsoAfterOneMoreTryThatFailed()
    {
        var (m, _, leftPausedAt) = await Left();
        Assert.False(string.IsNullOrEmpty(leftPausedAt));

        _targetClock!.Now += TimeSpan.FromMinutes(5);
        await Connect(m);
        Assert.Equal(1, Here(m).Teams);
        Assert.True(RecordOf(m)["teamLeft"]!.GetValue<bool>());
        Assert.Equal(leftPausedAt, RecordOf(m)["leftPausedAt"]!.GetValue<string>());

        CanDelete(m);
        _targetClock.Now += TimeSpan.FromMinutes(5);
        Restart(m);
        await Connect(m);
        Assert.Equal((0, 0, 0, 0, 0), Here(m));
        Assert.False(RecordOf(m)["teamLeft"]!.GetValue<bool>());
    }
}
