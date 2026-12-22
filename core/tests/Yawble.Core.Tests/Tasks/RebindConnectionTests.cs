using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Connections;
using Yawble.Core.Tasks;

namespace Yawble.Core.Tests.Tasks;

/// <summary>
/// Linking a Connection from an import binds the programs' open bindings (no Connection chosen yet) that read it to the chosen one, through
/// the check of a by-hand edit: the Connection and the field must be there, and a standing "Always allow" that no longer covers the program is
/// asked again. Only open bindings are changed and checked; a binding that has a Connection is never moved by name.
/// </summary>
[Trait("Speed", "Slow")]
public class RebindConnectionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Token = "rebind-token-value-0123456789";

    private static long AddConnection(TaskFixture f, string name, params string[] fields) =>
        f.Conns!.Save(null, name, [.. fields.Select(k => new ConnectionField(k, k, true, null))],
            fields.ToDictionary(k => k, k => Token + k)).Id;

    private static HostTaskDef Bound(TaskFixture f, string name, long id, string connectionName) =>
        f.Def(name, watch: ["other.txt"]) with { EnvFromConnections = [new EnvBinding("GH_TOKEN", id.ToString(), "token", connectionName)] };

    private static async Task AlwaysAllow(TaskFixture f, string name)
    {
        var cover = await f.Svc.AlwaysCoverAsync(f.TeamId, name, Ct);
        Assert.True((await f.Svc.AlwaysAllowAsync(f.TeamId, name, cover.Key, Ct)).On);
    }

    private static Task<string> State(TaskFixture f, string name) => f.Svc.ApprovalStateAsync(f.Svc.Store.Task(f.TeamId, name)!, Ct);

    /// <summary>What an import leaves: the bindings of the program have no Connection (the approval, made before, stays as the import carried it).</summary>
    private static void Open(TaskFixture f, string program, params (string Variable, string ConnectionName)[] bindings)
    {
        var json = "[" + string.Join(",", bindings.Select(b => $"{{\"name\":\"{b.Variable}\",\"connectionId\":\"\",\"field\":\"token\",\"connectionName\":\"{b.ConnectionName}\"}}")) + "]";
        using var c = new SqliteConnection(f.Db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE host_tasks SET env_from_connections = $e WHERE name = $n;";
        cmd.Parameters.AddWithValue("$e", json);
        cmd.Parameters.AddWithValue("$n", program);
        cmd.ExecuteNonQuery();
    }

    private static Func<string, bool> Reads(string name) => n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase);

    [Fact]
    public async Task TheOpenBindingsThatReadTheConnection_AreBoundToTheChosenOne_AndAnAlwaysAllowAsksAgain()
    {
        using var f = new TaskFixture(withConnections: true);
        var from = AddConnection(f, "Release keys", "token");
        var to = AddConnection(f, "Team keys", "token");
        await f.SaveAsync(Bound(f, "build", from, "Release keys"));
        await f.SaveAsync(Bound(f, "kept", from, "Release keys")); // has a Connection: never moved by name
        await AlwaysAllow(f, "build");
        await AlwaysAllow(f, "kept");
        Open(f, "build", ("GH_TOKEN", "Release keys"));

        var result = f.Svc.RebindConnection(f.TeamId, Reads("release KEYS"), to);

        Assert.Equal(["build"], result.Changed);
        Assert.True(result.AnyRead);
        var binding = Assert.Single(f.Svc.Store.Task(f.TeamId, "build")!.Def.EnvFromConnections);
        Assert.Equal((to.ToString(), "Team keys", "token"), (binding.ConnectionId, binding.ConnectionName, binding.Field));
        Assert.Equal("asks", await State(f, "build"));
        Assert.Equal("always", await State(f, "kept"));
        Assert.Equal(from.ToString(), f.Svc.Store.Task(f.TeamId, "kept")!.Def.EnvFromConnections[0].ConnectionId);
    }

    [Fact]
    public async Task AChosenConnectionWithoutTheField_IsRefused_AndNothingIsChanged()
    {
        using var f = new TaskFixture(withConnections: true);
        var from = AddConnection(f, "Release keys", "token");
        var wrong = AddConnection(f, "Wrong keys", "key");
        await f.SaveAsync(Bound(f, "build", from, "Release keys"));
        await AlwaysAllow(f, "build");
        Open(f, "build", ("GH_TOKEN", "Release keys"));

        var refusal = Assert.Throws<ArgumentException>(() => f.Svc.RebindConnection(f.TeamId, Reads("Release keys"), wrong));

        Assert.Contains("token", refusal.Message);
        Assert.True(Assert.Single(f.Svc.Store.Task(f.TeamId, "build")!.Def.EnvFromConnections).IsOpen);
        Assert.NotEqual("asks", await State(f, "build")); // its approval was not revoked
        Assert.Throws<ArgumentException>(() => f.Svc.RebindConnection(f.TeamId, Reads("Release keys"), 9999));
    }

    [Fact]
    public async Task NoProgramReadingTheConnection_ChangesNothing_AndSaysNoneReadsIt()
    {
        using var f = new TaskFixture(withConnections: true);
        var from = AddConnection(f, "Release keys", "token");
        var to = AddConnection(f, "Team keys", "token");
        await f.SaveAsync(Bound(f, "build", from, "Release keys"));

        var none = f.Svc.RebindConnection(f.TeamId, Reads("Nothing reads this"), to);
        Assert.Empty(none.Changed);
        Assert.False(none.AnyRead);
        // one that is read but has a Connection already: nothing to change, and not a failure
        var linked = f.Svc.RebindConnection(f.TeamId, Reads("Release keys"), to);
        Assert.Empty(linked.Changed);
        Assert.True(linked.AnyRead);
        Assert.Equal(from.ToString(), f.Svc.Store.Task(f.TeamId, "build")!.Def.EnvFromConnections[0].ConnectionId);
    }

    [Fact]
    public async Task AProgramThatReadsTwoConnections_IsLinkedOneAtATime_AndTheOtherStaysOpen()
    {
        using var f = new TaskFixture(withConnections: true);
        var one = AddConnection(f, "Target one", "token");
        var two = AddConnection(f, "Target two", "token");
        await f.SaveAsync(f.Def("build", watch: ["other.txt"]));
        Open(f, "build", ("VAR_A", "Keys one"), ("VAR_B", "Keys two"));

        var first = f.Svc.RebindConnection(f.TeamId, Reads("Keys one"), one);

        Assert.Equal(["build"], first.Changed);
        var after = f.Svc.Store.Task(f.TeamId, "build")!.Def.EnvFromConnections;
        Assert.Equal((one.ToString(), "Target one"), (after.Single(b => b.Name == "VAR_A").ConnectionId, after.Single(b => b.Name == "VAR_A").ConnectionName));
        Assert.Equal(("", "Keys two"), (after.Single(b => b.Name == "VAR_B").ConnectionId, after.Single(b => b.Name == "VAR_B").ConnectionName));

        f.Svc.RebindConnection(f.TeamId, Reads("Keys two"), two);
        Assert.All(f.Svc.Store.Task(f.TeamId, "build")!.Def.EnvFromConnections, b => Assert.False(b.IsOpen));
    }

    [Fact]
    public async Task AnOpenBinding_IsARefusalWithItsReason_AtRunTimeAndInAByHandEdit_NeverAnotherKindOfException()
    {
        using var f = new TaskFixture(withConnections: true);
        var unrelated = AddConnection(f, "Unrelated", "token");
        var def = f.Def("build", watch: ["other.txt"]) with { EnvFromConnections = [new EnvBinding("GH_TOKEN", "", "token", "Release keys")] };

        var (values, problems) = TaskProcess.ReadBindings(def.EnvFromConnections, f.Conns);
        Assert.Empty(values);
        Assert.Contains("no Connection is chosen", Assert.Single(problems));
        Assert.DoesNotContain(Token, problems[0]);
        Assert.Contains("no Connection is chosen", Assert.Throws<ArgumentException>(() => HostTaskRules.Validate(def)).Message);
        Assert.Contains("no Connection is chosen", Assert.Throws<ArgumentException>(() => HostTaskRules.ValidateBindings(def, f.Conns)).Message);
        Assert.Contains("no Connection is chosen", (await Assert.ThrowsAsync<ArgumentException>(() => f.SaveAsync(def))).Message);
        // never resolved by the number it might have had, nor by the name
        Assert.True(unrelated > 0);
        var named = new EnvBinding("GH_TOKEN", "", "token", "Unrelated");
        Assert.NotEmpty(TaskProcess.ReadBindings([named], f.Conns).Problems);
    }

    [Fact]
    public async Task ACarriedAlwaysAllow_IsAskedAgain_AfterItsConnectionIsLinked_AsAnEditByHandAsks()
    {
        using var source = new TaskFixture(withConnections: true);
        using var dest = new TaskFixture(withConnections: true);
        // the source: a program that reads "Release keys", run once and allowed always
        var there = AddConnection(source, "Release keys", "token");
        using (Yawble.Core.Provenance.Actor.Use(Yawble.Core.Provenance.Actor.Window))
            await source.SaveAsync(source.Def() with { EnvFromConnections = [new EnvBinding("GH_TOKEN", there.ToString(), "token", "Release keys")] });
        var ask = await source.Request();
        Assert.Equal(RequestKind.Asked, ask.Kind);
        using (Yawble.Core.Provenance.Actor.Use(Yawble.Core.Provenance.Actor.Window)) await source.Finish(await source.Svc.ApproveAsync(ask.AskId!.Value, always: true, Ct));
        var pin = (await source.Svc.CarriedPinAsync(source.Svc.Store.Task(source.TeamId, "build")!, Ct))! with { From = "SOURCE-PC" };

        // the destination as an import leaves it: the same program, its binding open, the approval carried
        var other = AddConnection(dest, "Team keys", "token");
        var same = AddConnection(dest, "Release keys", "token");
        using (Yawble.Core.Provenance.Actor.Use(Yawble.Core.Provenance.Actor.Window))
            await dest.SaveAsync(dest.Def() with { EnvFromConnections = [new EnvBinding("GH_TOKEN", same.ToString(), "token", "Release keys")] });
        var task = dest.Svc.Store.Task(dest.TeamId, "build")!;
        dest.Svc.Store.MarkAllowed(task.Id, here: true);
        dest.Svc.Store.SetCarriedApproval(task.Id, pin, "person", "app", "2026-12-20T10:00:00.0000000+00:00");
        Open(dest, "build", ("GH_TOKEN", "Release keys"));
        Assert.Equal("always", await State(dest, "build")); // the carried approval covers the open binding: nothing is asked

        // linked to a Connection of another name: what runs is not what was approved
        var result = dest.Svc.RebindConnection(dest.TeamId, Reads("Release keys"), other);

        Assert.Equal(["build"], result.Changed);
        Assert.NotEqual("always", await State(dest, "build"));

        // linked to a Connection with the very name it approved: still an edit of the program, so it asks as well (the same check as by hand)
        using var again = new TaskFixture(withConnections: true);
        var keys = AddConnection(again, "Release keys", "token");
        using (Yawble.Core.Provenance.Actor.Use(Yawble.Core.Provenance.Actor.Window))
            await again.SaveAsync(again.Def() with { EnvFromConnections = [new EnvBinding("GH_TOKEN", keys.ToString(), "token", "Release keys")] });
        var again1 = again.Svc.Store.Task(again.TeamId, "build")!;
        again.Svc.Store.MarkAllowed(again1.Id, here: true);
        again.Svc.Store.SetCarriedApproval(again1.Id, pin, "person", "app", "2026-12-20T10:00:00.0000000+00:00");
        Open(again, "build", ("GH_TOKEN", "Release keys"));
        again.Svc.RebindConnection(again.TeamId, Reads("Release keys"), keys);
        Assert.Equal("asks", await State(again, "build"));
    }
}
