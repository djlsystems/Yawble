using Yawble.Core.Bus;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// A team's branch part (team/&lt;part&gt;, members/&lt;part&gt;/...) is unique on the computer: a new name, a rename and the
/// live check refuse a part another team has (its kept part or its name's slug, archived and paused teams too), the
/// message names that team and a free name, and a delete frees the part. The Concierge's and the MCP team_create reach
/// the same teams.create route. Each test names its teams uniquely: the kept branch parts are the process's. Fakes only.
/// </summary>
public class TeamBranchPartTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Tag() => Guid.NewGuid().ToString("N")[..6];

    private static async Task<Exception> Refused(Task task) => await Assert.ThrowsAnyAsync<Exception>(() => task);

    [Fact]
    public async Task Create_RefusesADifferentNameWithTheSameSlug_NamingTheOtherTeamAndAFreeName()
    {
        await using var rig = await TeamRig.StartAsync();
        var tag = Tag();
        await rig.Create($"Quokka {tag}");
        var e = await Refused(rig.Create($"quokka-{tag}"));
        Assert.Contains($"Quokka {tag}", e.Message);
        Assert.Contains($"quokka-{tag}-2", e.Message);
        Assert.DoesNotContain((await rig.Engine.TeamsAsync(Ct)), t => t.Name == $"quokka-{tag}");
    }

    [Fact]
    public async Task Create_RefusesAPartAnotherTeamKeptByARename()
    {
        await using var rig = await TeamRig.StartAsync();
        var tag = Tag();
        var id = await rig.Create($"Old Name {tag}");
        await rig.Engine.RenameTeamAsync(id, $"New Name {tag}", Ct);
        var e = await Refused(rig.Create($"old-name-{tag}"));
        Assert.Contains($"New Name {tag}", e.Message);
        // The renamed team's slug is free again for anyone but it keeps its old part.
        Assert.Equal($"old-name-{tag}", TeamRepos.BranchPartOf($"New Name {tag}"));
        await rig.Create($"New Name {tag} too");
    }

    [Fact]
    public async Task Rename_RefusesAnotherTeamsPart_AndKeepsItsOwn()
    {
        await using var rig = await TeamRig.StartAsync();
        var tag = Tag();
        await rig.Create($"Wombat {tag}");
        var id = await rig.Create($"Echidna {tag}");
        var e = await Refused(rig.Engine.RenameTeamAsync(id, $"WOMBAT-{tag}", Ct));
        Assert.Contains($"Wombat {tag}", e.Message);
        Assert.Equal($"Echidna {tag}", rig.Store.Team(id)!.Name);
        // Its own part is not "another team's": a change of letter case alone is fine.
        await rig.Engine.RenameTeamAsync(id, $"ECHIDNA {tag}", Ct);
        // A name whose slug is the team's own earlier part is allowed to come back.
        await rig.Engine.RenameTeamAsync(id, $"Other {tag}", Ct);
        await rig.Engine.RenameTeamAsync(id, $"echidna-{tag}", Ct);
    }

    [Fact]
    public async Task ADelete_FreesThePart()
    {
        await using var rig = await TeamRig.StartAsync();
        var tag = Tag();
        var id = await rig.Create($"Numbat {tag}");
        await Refused(rig.Create($"numbat-{tag}"));
        await rig.Engine.DeleteTeamAsync($"Numbat {tag}", Ct);
        await rig.Create($"numbat-{tag}");
        Assert.Equal(0, rig.Store.Teams().Count(t => t.Id == id));
    }

    [Fact]
    public async Task ArchivedAndPausedTeams_StillReserveTheirPart()
    {
        await using var rig = await TeamRig.StartAsync();
        var tag = Tag();
        await rig.Create($"Archived {tag}");
        await rig.Create($"Paused {tag}");
        await rig.Engine.ArchiveTeamAsync($"Archived {tag}", Ct);
        await rig.Engine.PauseTeamAsync($"Paused {tag}", Ct);
        await Refused(rig.Create($"archived-{tag}"));
        await Refused(rig.Create($"paused-{tag}"));
    }

    [Fact]
    public async Task TheLiveCheck_SaysFreeOrWhoHasItAndAFreeName()
    {
        await using var rig = await TeamRig.StartAsync();
        var tag = Tag();
        var id = await rig.Create($"Bilby {tag}");
        var taken = (await rig.Call("teams.checkBranchName", new { name = $"bilby-{tag}" }))!.AsObject();
        Assert.False(taken["free"]!.GetValue<bool>());
        Assert.Equal($"Bilby {tag}", taken["team"]!.GetValue<string>());
        Assert.Equal($"bilby-{tag}-2", taken["suggestion"]!.GetValue<string>());
        // Checking the team's own name while renaming it: free.
        Assert.True((await rig.Call("teams.checkBranchName", new { name = $"BILBY {tag}", teamId = id }))!["free"]!.GetValue<bool>());
        Assert.True((await rig.Call("teams.checkBranchName", new { name = $"Free {tag}" }))!["free"]!.GetValue<bool>());
        Assert.True((await rig.Call("teams.checkBranchName", new { name = "" }))!["free"]!.GetValue<bool>());
    }

    [Fact]
    public void TheHelper_SkipsTheTeamBeingRenamed_AndFindsTheFreeName()
    {
        var tag = Tag();
        string[] names = [$"A {tag}", $"a-{tag}-2"];
        Assert.Equal($"A {tag}", TeamRepos.BranchPartHolder($"a-{tag}", names));
        Assert.Null(TeamRepos.BranchPartHolder($"a-{tag}", names, except: $"a {tag}"));
        Assert.Equal($"a-{tag}-3", TeamRepos.FreeNameFor($"a-{tag}", names));
    }
}
