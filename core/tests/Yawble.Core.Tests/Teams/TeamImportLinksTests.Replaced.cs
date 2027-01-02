using Xunit;
using Yawble.Core.Provenance;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// What is left in the Ready box of a Connection that another one was linked in place of, from the box (teams.readyLink) and during the import:
/// its secret item stays only while something of the team still uses the name. Same fake computers as the other tests of this class.
/// </summary>
public partial class TeamImportLinksTests
{
    private const string Lost = "Release keys", CallsFailText = "calls through the Connection Release keys fail";

    private static string UserTable(string sort) => sort switch { "api" => "apis", "mcp" => "mcp_servers", _ => "email_integrations" };

    private static long User(Pc pc, string sort, long connection)
    {
        var id = pc.Add(sort, $"{sort}-user");
        pc.Sql($"UPDATE {UserTable(sort)} SET connection_id = {connection} WHERE id = {id}");
        return id;
    }

    private static async Task<List<ReadyItem>> OfLost(Pc pc, long team) => [.. (await pc.Items(team)).Where(i => i.Name == Lost)];

    private static long StoredSecrets(Pc pc, long team, string subject = "connection") =>
        pc.Scalar($"SELECT count(*) FROM team_ready_items WHERE team_id = {team} AND kind = 'secret' AND name = '{Lost}' AND (subject = '{subject}' OR subject LIKE '{subject}|%')");

    /// <summary>
    /// Alpha, whose program reads "Release keys", imported where that Connection is not; then, with a <paramref name="user"/>, it is made, used by
    /// it and deleted again. "Build keys" is made.
    /// </summary>
    private async Task<(Pc Target, long Team, string Key, long User, long Build)> LostConnection(string? user)
    {
        var (file, ids) = await ProgramFile(Lost);
        var target = await NewPc("target", programs: true);
        target.Engine.DependencyProbe = RealProbe(target);
        var team = (await target.Engine.ImportTeamAsync(file, "Alpha", Ct, goAheadAnyway: true, linking: ImportLinking.None)).TeamId;
        long row = 0;
        if (user is not null)
        {
            var old = target.NewConnection(Lost);
            row = User(target, user, old);
            target.Link(user, row, team);
            using (Actor.Use(Actor.Window)) Assert.True(target.Conns!.Remove(old));
        }
        return (target, team, Key("connection", ids[Lost]), row, target.NewConnection("Build keys"));
    }

    [Theory]
    [InlineData("api")]
    [InlineData("mcp")]
    [InlineData("email")]
    public async Task LinkingAnotherFromTheBox_KeepsTheSecretItem_WhileARecordedUserHasNoConnection(string user)
    {
        var (target, team, key, row, build) = await LostConnection(user);

        var link = Assert.Single(await OfLost(target, team));
        Assert.Equal("notLinked", link.Kind);
        Assert.EndsWith($"Without it the program build cannot run. Calls through the Connection {Lost} fail", link.Fails);

        await target.Engine.ReadyLinkAsync(team, key, build, false, Ct);

        var left = Assert.Single(await OfLost(target, team));
        Assert.Equal(("secret", CallsFailText), (left.Kind, left.Fails));

        target.Sql($"UPDATE {UserTable(user)} SET connection_id = {build} WHERE id = {row}");
        Assert.Empty(await OfLost(target, team));
    }

    [Theory]
    [InlineData(null)] // the import's item, which records no user
    [InlineData("api")] // a recorded user that has another Connection by now
    public async Task LinkingAnotherFromTheBox_WithNoUserLeft_RemovesTheSecretItem_AndLeavesAMovesItem(string? user)
    {
        var (target, team, key, row, build) = await LostConnection(user);
        if (user is not null) target.Sql($"UPDATE {UserTable(user)} SET connection_id = {build} WHERE id = {row}");
        target.Sql($"INSERT INTO team_ready_items (team_id, kind, name, subject, fails, fix, created_at, link_entry) VALUES ({team}, 'secret', '{Lost}', 'connectionConfirm', 'f', 'x', 't', '')");
        Assert.Equal(1, StoredSecrets(target, team));

        await target.Engine.ReadyLinkAsync(team, key, build, false, Ct);

        Assert.Equal(0, StoredSecrets(target, team));
        Assert.Equal(1, StoredSecrets(target, team, "connectionConfirm"));
    }

    [Fact]
    public async Task ARecordThatCannotBeRead_KeepsTheSecretItem_AndTheLinkIsMade()
    {
        var (target, team, key, _, build) = await LostConnection("api");
        target.Sql($"UPDATE team_ready_items SET link_entry = 'not json' WHERE team_id = {team} AND kind = 'secret'");
        Assert.EndsWith("Without it the program build cannot run", Assert.Single(await OfLost(target, team)).Fails);

        await target.Engine.ReadyLinkAsync(team, key, build, false, Ct);

        Assert.Equal(build.ToString(), Assert.Single(target.Bindings(team, "build")).ConnectionId);
        Assert.Empty(await target.LinkItems(team));
        Assert.Equal(1, StoredSecrets(target, team));
    }

    [Fact]
    public async Task LinkingAnotherInTheImport_RemovesTheSecretItemOfAConnectionThatIsNotHere()
    {
        var (file, ids) = await ProgramFile(Lost);
        var target = await NewPc("target", programs: true);
        target.Engine.DependencyProbe = RealProbe(target);
        var build = target.NewConnection("Build keys");

        var team = (await target.Engine.ImportTeamAsync(file, "Alpha", Ct, goAheadAnyway: true, linking: Picks((ids[Lost], build)))).TeamId;

        Assert.Equal(build.ToString(), Assert.Single(target.Bindings(team, "build")).ConnectionId);
        Assert.Empty(await OfLost(target, team));
        Assert.Equal(0, StoredSecrets(target, team));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("api")]
    [InlineData("mcp")]
    [InlineData("email")]
    public async Task LinkingAnotherInTheImport_WhenTheConnectionIsHereWithoutItsValue_KeepsTheSecretItemOnlyWhileItIsUsed(string? user)
    {
        var (file, ids) = await ProgramFile(Lost);
        var target = await NewPc("target", programs: true);
        var here = target.NewConnection(Lost);
        // the store in memory cannot say that a value is missing: the probe says so
        var connections = target.Conns!;
        target.Engine.DependencyProbe = new DependencyProbe(
            connectionExists: (_, name) => connections.Index().Any(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)),
            connectionState: (_, name, fields) => name == Lost ? ConnectionState.NotWorking : ConnectionReadiness.Of(connections, name, fields));
        // on for every team: the imported one too
        if (user is not null) target.Sql($"UPDATE {UserTable(user)} SET enabled_all = 1 WHERE id = {User(target, user, here)}");
        var build = target.NewConnection("Build keys");

        var team = (await target.Engine.ImportTeamAsync(file, "Alpha", Ct, goAheadAnyway: true, linking: Picks((ids[Lost], build)))).TeamId;

        Assert.Equal(build.ToString(), Assert.Single(target.Bindings(team, "build")).ConnectionId);
        Assert.Equal(user is null ? 0 : 1, StoredSecrets(target, team));
        Assert.Equal(user is null ? [] : new[] { "secret" }, (await OfLost(target, team)).Select(i => i.Kind));
    }

    [Fact]
    public async Task ALinkThatFailsInTheImport_KeepsTheSecretItem()
    {
        var (file, ids) = await ProgramFile(Lost);
        var target = await NewPc("target"); // no program service: the link of a Connection fails
        var build = target.Sql("INSERT INTO connections (name, store_key, kind, fields, created_at, updated_at) VALUES ('Build keys', 'k', 'secret', '[]', 't', 't')");

        var team = (await target.Engine.ImportTeamAsync(file, "Alpha", Ct, goAheadAnyway: true, linking: Picks((ids[Lost], build)))).TeamId;

        Assert.Contains("could not be linked", Assert.Single(await target.LinkItems(team)).Fails);
        Assert.Equal(1, StoredSecrets(target, team));
    }
}
