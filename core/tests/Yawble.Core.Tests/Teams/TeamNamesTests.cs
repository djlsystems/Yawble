using Microsoft.Data.Sqlite;
using Yawble.Core.Bus;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>The team-name normaliser, creating and renaming through it, and the repeatable migration of stored names.</summary>
public class TeamNamesTests
{
    private static string Unique(string name) => $"{name} {Guid.NewGuid().ToString("N")[..6]}";

    [Theory]
    [InlineData("a b", "a b")]
    [InlineData("  a b  ", "a b")]
    [InlineData("a    b", "a b")]
    [InlineData("a\tb", "a b")]
    [InlineData("a  b", "a b")]
    [InlineData(" a b\r\n", "a b")]
    [InlineData("a​b", "a b")]
    [InlineData("   ", "")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void Normalize_TrimsAndCollapsesWhiteSpace(string? input, string expected) =>
        Assert.Equal(expected, TeamNames.Normalize(input));

    [Fact]
    public void Find_MatchesBySpacingAndCase_AndNotFoundListsTheRealNames()
    {
        var names = new[] { "Yawble test team", "Other" };
        Assert.Equal("Yawble test team", TeamNames.Find(names, n => n, "Yawble test  team"));
        Assert.Equal("Yawble test team", TeamNames.Find(names, n => n, "yawble TEST team "));
        Assert.Null(TeamNames.Find(names, n => n, "Yawble testteam"));
        Assert.Null(TeamNames.Find(names, n => n, "  "));
        Assert.Equal("there is no team 'Nope '. Teams: Yawble test team, Other", TeamNames.NotFound("Nope ", names));
    }

    [Fact]
    public void Same_ComparesNormalisedIgnoringCase()
    {
        Assert.True(TeamNames.Same("Yawble  Test ", "yawble test"));
        Assert.True(TeamNames.Same("a b", "A B"));
        Assert.False(TeamNames.Same("ab", "a b"));
        Assert.True(TeamNames.Same(null, " "));
    }

    private static void Sql(TeamRig rig, string sql, params (string, object)[] args)
    {
        using var c = new SqliteConnection(rig.Db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (k, v) in args) cmd.Parameters.AddWithValue(k, v);
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public async Task Create_StoresTheNormalisedName_AndRefusesItsSpacingTwin()
    {
        await using var rig = await TeamRig.StartAsync();
        var core = Unique("a");
        var id = await rig.Create("  " + core.Replace(" ", "  ") + " ");
        Assert.Equal(core, rig.Store.Team(id)!.Name);
        var twin = await rig.Refused("teams.create", new { noRepo = true, name = core.ToUpperInvariant().Replace(" ", "\t"), managerCli = "claude", members = Array.Empty<object>() });
        Assert.Equal("exists", twin.Code);
    }

    [Fact]
    public async Task Rename_StoresTheNormalisedName()
    {
        await using var rig = await TeamRig.StartAsync();
        var id = await rig.Create(Unique("Quokka Works"));
        var target = Unique("Wombat Works");
        await rig.Call("teams.rename", new { teamId = id, name = " " + target.Replace(" ", "  ") + "\t" });
        Assert.Equal(target, rig.Store.Team(id)!.Name);
    }

    [Fact]
    public async Task Migration_NormalisesStoredNames_KeepsFolderAndKey_AndIsRepeatable()
    {
        await using var rig = await TeamRig.StartAsync();
        var good = Unique("Fine Team");
        var goodId = await rig.Create(good);
        var core = Unique("Yawble test team");
        var id = await rig.Create(core, "YT");
        var dirty = " " + core.Replace(" ", "  ") + " ";
        Sql(rig, "UPDATE teams SET name = $n WHERE id = $i;", ("$n", dirty), ("$i", id));
        var folder = rig.Store.TeamFolder(id);

        var report = rig.Engine.NormalizeTeamNames();

        Assert.Single(report);
        Assert.Equal(core, rig.Store.Team(id)!.Name);
        Assert.Equal(good, rig.Store.Team(goodId)!.Name);
        Assert.Equal(folder, rig.Store.TeamFolder(id));
        Assert.Equal("YT", rig.Store.TeamKey(id)!.Key);
        Assert.Empty(rig.Engine.NormalizeTeamNames());
    }

    [Fact]
    public async Task Migration_LeavesATeamWhoseNormalNameAnotherTeamHas_AndReportsIt()
    {
        await using var rig = await TeamRig.StartAsync();
        var core = Unique("Twin Team");
        var firstId = await rig.Create(core);
        var secondId = await rig.Create(Unique("Other Team"));
        var dirty = core.ToUpperInvariant().Replace(" ", "   ");
        Sql(rig, "UPDATE teams SET name = $n WHERE id = $i;", ("$n", dirty), ("$i", secondId));

        var report = rig.Engine.NormalizeTeamNames();

        Assert.Single(report);
        Assert.Contains("keeps its name", report[0]);
        Assert.Equal(core, rig.Store.Team(firstId)!.Name);
        Assert.Equal(dirty, rig.Store.Team(secondId)!.Name);
        Assert.Single(rig.Engine.NormalizeTeamNames());
    }
}
