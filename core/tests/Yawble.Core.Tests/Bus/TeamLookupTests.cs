using Yawble.Core.Bus;
using Xunit;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// One team is read by its id or its name in one row read, with the answer the list of all teams gives: by name in
/// any case, and only a team that has a member.
/// </summary>
public class TeamLookupTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ATeam_IsFoundByIdAndByName_InOneRowRead()
    {
        using var db = new TempDb();
        var store = db.OpenStore();
        await using var engine = new BusEngine(store, new ScriptedRunner()); // not started: it owns and closes the store
        await engine.CreateTeamAsync("Alpha", ct: Ct);
        await engine.AddMemberAsync("Alpha", "M1", ct: Ct);
        await engine.CreateTeamAsync("Beta", ct: Ct);

        foreach (var team in store.Teams())
        {
            Assert.Equal(team, store.Team(team.Id));
            Assert.Equal(team.Id, store.TeamIdOf(team.Name));
            Assert.Equal(team.Id, store.TeamIdOf(team.Name.ToUpperInvariant()));
        }
        Assert.Null(store.Team(999));
        Assert.Null(store.TeamIdOf("Gamma"));
        Assert.Null(store.TeamIdOf(store.CreateTeam("Empty") > 0 ? "Empty" : "")); // a team with no member is not found by name

        // By name through the engine: any case, and one statement for the id.
        var statements = new List<string>();
        store.Statement = statements.Add;
        var status = await engine.TeamStatusAsync("ALPHA", Ct);
        store.Statement = null;
        Assert.Equal(["Manager", "M1"], status.Select(m => m.Name));
        Assert.StartsWith("SELECT t.id FROM teams", statements[0]);

        var refusal = await Assert.ThrowsAsync<BusRefusal>(() => engine.TeamStatusAsync("Gamma", Ct));
        Assert.Equal("no_such_team", refusal.Code);
    }
}
