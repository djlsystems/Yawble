using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>What happens to the team between the undo's look at it and its delete: a team that is no longer the one the undo looked at stays.</summary>
public partial class TeamMoveCreatesTests
{
    private static string NotesFile(Move m) => Path.Combine(m.Target.Engine.Repos!.TeamRoot("Alpha"), "documents", "race.md");

    private static void WriteNotes(Move m)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(NotesFile(m))!);
        File.WriteAllText(NotesFile(m), "# notes");
    }

    /// <summary>A move ready to be taken back: staged (a first try), or cancelled with its team left behind (a later try).</summary>
    private async Task<(Move M, long Team)> ToTakeBack(bool later)
    {
        _targetFolders = true;
        _targetClock = new FixedClock(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        if (!later)
        {
            var arrived = await Arrived();
            return (arrived, arrived.Target.Count("SELECT id FROM teams"));
        }
        var (m, team, leftPausedAt) = await Left();
        Assert.False(string.IsNullOrEmpty(leftPausedAt));
        CanDelete(m);
        return (m, team);
    }

    private static async Task TakeBack(Move m, bool later)
    {
        if (later) await Connect(m);
        else Assert.Equal("restored", await m.In.CancelAsync(MoveId, "test", Ct));
    }

    [Theory]
    [InlineData(false, "made again")]
    [InlineData(false, "made again with the same id")]
    [InlineData(true, "made again")]
    [InlineData(true, "made again with the same id")]
    [InlineData(true, "resumed and paused again")]
    [InlineData(true, "archived")]
    public async Task ATeamThatChangesJustBeforeTheUndoDeletesIt_Stays_WithItsFolderAndWhatItUses(bool later, string what)
    {
        var (m, team) = await ToTakeBack(later);
        var engine = m.Target.Engine;
        var ran = 0;
        var now = team;
        m.In.BeforeUndoDelete = async () =>
        {
            ran++;
            switch (what)
            {
                case "resumed and paused again":
                    await engine.ResumeTeamAsync("Alpha", Ct);
                    _targetClock!.Now += TimeSpan.FromMinutes(5);
                    await engine.PauseTeamAsync("Alpha", Ct);
                    break;
                case "archived":
                    // The clock stands still, so only the archive tells it from the team that was left.
                    await engine.ArchiveTeamAsync("Alpha", Ct);
                    break;
                default:
                    await engine.DeleteTeamAsync("Alpha", Ct);
                    if (what.EndsWith("same id", StringComparison.Ordinal)) m.Target.Sql("UPDATE sqlite_sequence SET seq = $s WHERE name = 'teams'", ("$s", team - 1));
                    now = await engine.CreateTeamAsync("Alpha", ct: Ct);
                    Assert.Equal(what.EndsWith("same id", StringComparison.Ordinal), now == team);
                    // Paused at the very time of the first one: the pause does not tell them apart.
                    await engine.PauseTeamAsync("Alpha", Ct);
                    break;
            }
            WriteNotes(m);
            m.Target.Sql("INSERT OR IGNORE INTO api_teams (api_id, team_id) SELECT id, $t FROM apis WHERE name = 'Twilio'", ("$t", now));
        };

        await TakeBack(m, later);

        void Stays()
        {
            Assert.Equal(1, m.Target.Count("SELECT count(*) FROM teams WHERE id = $t AND name = 'Alpha'", ("$t", now)));
            Assert.Equal((1, 1, 0, 1, 0), Here(m));
            Assert.True(File.Exists(NotesFile(m)));
            Assert.Equal(TwilioToken, m.Target.SecretOf("Twilio account", "token"));
            Assert.False(RecordOf(m)["teamLeft"]!.GetValue<bool>());
            Assert.Null(RecordOf(m)["teamId"]);
            Assert.Null(RecordOf(m)["leftPausedAt"]);
        }
        Assert.Equal(1, ran);
        Stays();
        Assert.Contains(m.Target.Log, l => l.Contains(MoveId, StringComparison.Ordinal) && l.Contains("Alpha", StringComparison.Ordinal) && l.EndsWith("it was kept", StringComparison.Ordinal));

        // The next connect does not come back to it.
        await Connect(m);
        Assert.Equal(1, ran);
        Stays();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ATeamThatNothingHappensToBeforeTheUndoDeletesIt_GoesWithItsFolder(bool later, bool resumedBefore)
    {
        var (m, _) = await ToTakeBack(later);
        if (resumedBefore) await m.Target.Engine.ResumeTeamAsync("Alpha", Ct);
        WriteNotes(m);
        var folder = m.Target.Engine.Repos!.TeamRoot("Alpha");
        var ran = 0;
        m.In.BeforeUndoDelete = () => { ran++; return Task.CompletedTask; };

        await TakeBack(m, later);

        Assert.Equal(1, ran);
        Assert.Equal((0, 0, 0, 0, 0), Here(m));
        Assert.False(Directory.Exists(folder));
        Assert.False(RecordOf(m)["teamLeft"]!.GetValue<bool>());
    }
}
