using Xunit;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

/// <summary>The audit lines of a move that creates: what the old computer packed, what a rollback took back and what the person removed, by name only.</summary>
public partial class TeamMoveCreatesTests
{
    private static List<(string? Target, string Outcome)> Audited(Pc pc, string method) =>
        [.. pc.Engine.Audit!.Recent(500).Where(r => r.Method == method).Select(r => ((string?)r.Target, r.Outcome))];

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheOldComputer_SaysWhoseSettingsItPacked_OnlyForAMoveThatCreates(bool links)
    {
        var m = await NewMove();
        await Send(m, secrets: true, links: links);
        var lines = Audited(m.Source, "teams.moveSettingsPacked");
        if (!links) { Assert.Empty(lines); return; }
        var (target, text) = Assert.Single(lines);
        Assert.Contains("Alpha", target);
        Assert.StartsWith("settings put into the package for Birch: ", text);
        foreach (var name in new[] { "Gmail", "Twilio", "Twilio account", "Calendar", "Calendar account" }) Assert.Contains(name, text);
        AssertNoValue(m.Source.AllLog);
        Assert.DoesNotContain("example", text);   // no address
    }

    [Fact]
    public async Task ARollback_SaysWhatWasRemoved_AndWhatWasKeptAndWhy()
    {
        var m = await Arrived();
        var beta = await m.Target.Engine.CreateTeamAsync("Beta", ct: Ct);
        m.Target.Sql("INSERT INTO api_teams (api_id, team_id) SELECT id, $t FROM apis WHERE name = 'Twilio'", ("$t", beta));
        await m.In.CancelAsync(MoveId, "test", Ct);
        await m.In.CancelAsync(MoveId, "test", Ct);   // again: nothing more to say

        var (target, text) = Assert.Single(Audited(m.Target, "teams.moveTakenBack"));
        Assert.Contains("Alpha", target);
        Assert.Equal("kept: Twilio (something else uses it), Twilio account (something else uses it); removed: Gmail, Calendar, Gmail, Calendar account", text);
        AssertNoValue(m.Target.AllLog);
    }

    [Fact]
    public async Task ARemove_SaysTheSame_AndASecondOneSaysOnlyWhatIsKeptAgain()
    {
        var (m, rpc, team) = await Activated();
        m.Target.Sql("UPDATE apis SET base_url = 'https://moved.example' WHERE name = 'Calendar'");
        await Call(rpc, RemoveCall, team);
        await Call(rpc, RemoveCall, team);

        // What was kept stays on the list, so the second Remove has something to say: the same kept, and nothing removed.
        var lines = Audited(m.Target, "teams.moveRemoved").ToList();
        Assert.Equal(2, lines.Count);
        Assert.All(lines, l => Assert.Contains("Alpha", l.Item1));
        Assert.Equal(["kept: Calendar (it was changed since the move), Calendar account (something else uses it)",
            "kept: Calendar (it was changed since the move), Calendar account (something else uses it); removed: Gmail, Twilio, Twilio account, Gmail"],
            lines.Select(l => l.Item2).Order(StringComparer.Ordinal));
        AssertNoValue(m.Target.AllLog);
    }

    [Fact]
    public void ALongLine_IsCut_AndKeepsWhatWasKept()
    {
        var text = TeamMoveNotes.AuditText(Enumerable.Range(1, 80).Select(i => "Entry number " + i), [new MoveKept("api", "Twilio", TeamMoveCreated.KeptUsed)])!;
        Assert.True(text.Length <= 280);
        Assert.StartsWith("kept: Twilio (something else uses it); removed: Entry number 1, ", text);
        Assert.Null(TeamMoveNotes.AuditText([], []));
    }
}
