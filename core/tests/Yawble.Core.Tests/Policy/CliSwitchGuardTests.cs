using System.Text.Json.Nodes;
using Yawble.Core.Agents;
using Yawble.Core.Tests.Agents;
using Yawble.Core.Agents.Profiles;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Policy;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Ui;
using Yawble.Core.Ui.Routes;
using Xunit;

namespace Yawble.Core.Tests.Policy;

/// <summary>
/// Changing a member's CLI, or moving members onto a base CLI, is refused when a launch on that CLI would refuse
/// their loosen grants. The install is a fake whose denied config folder is the one the grant overlaps.
/// </summary>
public class CliSwitchGuardTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Root => OperatingSystem.IsWindows() ? @"C:\YawbleGuard" : "/YawbleGuard";
    private static string Denied => Path.Combine(Root, "denied");
    private static string Other => Path.Combine(Root, "other");
    private static string Child => Path.Combine(Denied, "secrets");

    private static string Grant(string which) => which switch
    {
        "parent" => Root,
        "self" => Denied,
        "child" => Child,
        _ => throw new ArgumentOutOfRangeException(nameof(which)),
    };

    /// <summary>Claude's install denies <see cref="Denied"/>. Every other CLI denies a folder no grant in these tests uses.</summary>
    private static CliInstall Install(string cliId) => new()
    {
        ExecutablePath = Path.Combine(Root, cliId),
        Command = [cliId],
        ReadOnlyFolders = [],
        ConfigDenied = [cliId == AgentClis.Claude ? Denied : Path.Combine(Root, "unused")],
        PathFolders = [],
        Placeholder = true,
    };

    private static PolicyPatch Patch(string[]? readOnly, string[]? readWrite, string[]? hosts = null) =>
        new(readOnly is null && readWrite is null ? null : new FilesystemPatch(readOnly, readWrite),
            hosts is null ? null : new NetworkPatch(hosts));

    private sealed class World : IAsyncDisposable
    {
        public TempDb Db { get; } = new();
        public AgentProfileStore Store { get; }
        public BusEngine Engine { get; }

        public World()
        {
            var log = new AgentChangeLog(Db.ConnectionString);
            Store = new AgentProfileStore(Db.ConnectionString, log, new SqliteAgentUsage(Db.ConnectionString)) { CliInstallFor = Install };
            Engine = new BusEngine(Db.OpenStore(), new ScriptedRunner(), new BusOptions { IdleOffer = false }) { AgentResolver = Store };
        }

        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync();
            Db.Dispose();
        }
    }

    private static void SaveLoosen(string cs, long id, PolicyPatch patch)
    {
        var store = new PolicyStore(cs);
        var layout = PolicyFixtures.Layout(TargetOsExtensions.Host, AgentCli.Grok);
        store.SaveLoosen(id, patch, layout, store.PreviewLoosen(id, patch, layout));
    }

    private static PolicyPatch Loosen(string cs, long id) => new PolicyStore(cs).GetMember(id).Loosen;

    private static MemberRow Row(TempDb db, long id) => db.OpenStore().MemberRows(memberId: id).Single();

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public async Task DetectedInstallAndSignInStayGrantedWhileOnlyExistingConfigConflictsAreRemoved(bool delete, bool conflict, bool hostSignIn)
    {
        await using var world = new World();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var os = TargetOsExtensions.Host;
        var config = Path.Combine(home, ".grok");
        var downloads = Path.Combine(config, "downloads");
        var exe = Path.Combine(downloads, OperatingSystem.IsWindows() ? "grok.exe" : "grok");
        var auth = Path.Combine(config, "auth.json");
        var sibling = Path.Combine(config, "sessions");
        var absent = Path.Combine(home, "absent-grok-config");
        var fake = new FakeHost(os, home).File(exe, OperatingSystem.IsWindows() ? FakeHost.Pe : FakeHost.Elf)
            .File(auth, SignInTests.GrokAuthJson).File(Path.Combine(sibling, "session.json"), "{}").OnPath(downloads);
        fake.VersionOutput = "grok 1.0.100 (abc) [stable]";
        if (!hostSignIn) fake.Vars["GROK_HOME"] = absent;
        world.Store.CliInstallFor = null;
        world.Store.DetectionHostFor = fake.Host;
        world.Store.HostFolders = new FakeFolders(os, exe, auth, Path.Combine(sibling, "session.json"));
        var mine = world.Store.Duplicate(AgentCli.Grok, "Mine");
        var team = await world.Engine.CreateTeamAsync("Alpha", ct: Ct);
        var ada = await world.Engine.AddMemberAsync(team, "Ada", delete ? "Mine" : "claude", Ct);
        var safe = hostSignIn ? new[] { downloads, auth, Other } : new[] { downloads, absent, Other };
        SaveLoosen(world.Db.ConnectionString, ada.Id, Patch(safe, conflict ? [sibling] : null, ["pypi.org"]));

        async Task Change(bool remove)
        {
            if (delete)
            {
                var rpc = new AgentProfileRpc(world.Store, new AgentChangeLog(world.Db.ConnectionString));
                await rpc.DispatchAsync("agentProfiles.delete", new JsonObject
                {
                    ["id"] = mine.Id, ["moveToBase"] = true, ["removeConflictingGrants"] = remove,
                }, Ct);
            }
            else await world.Engine.UpdateMemberAsync(ada.Id, "grok", "", "", "default", Ct, removeConflictingGrants: remove);
        }

        if (conflict)
        {
            var refusal = await Record.ExceptionAsync(() => Change(false));
            Assert.NotNull(refusal);
            Assert.Contains("overlaps the implicitly denied", refusal.Message, StringComparison.Ordinal);
            Assert.Equal(delete ? "Mine" : "claude", Row(world.Db, ada.Id).Cli);
            Assert.NotNull(world.Store.Get(mine.Id));
            Assert.Equal(safe, Loosen(world.Db.ConnectionString, ada.Id).Filesystem!.Readonly);
            Assert.Equal([sibling], Loosen(world.Db.ConnectionString, ada.Id).Filesystem!.Readwrite);
        }
        await Change(conflict);
        Assert.Equal("grok", Row(world.Db, ada.Id).Cli);
        var left = Loosen(world.Db.ConnectionString, ada.Id);
        Assert.Equal(safe, left.Filesystem!.Readonly);
        Assert.Null(left.Filesystem.Readwrite);
        Assert.Equal(["pypi.org"], left.Network!.AllowHosts);
        Assert.NotEmpty(fake.Probes);
    }

    [Theory]
    [InlineData("readonly", "parent")]
    [InlineData("readonly", "self")]
    [InlineData("readonly", "child")]
    [InlineData("readwrite", "parent")]
    [InlineData("readwrite", "self")]
    [InlineData("readwrite", "child")]
    public async Task AnOverlappingGrantRefusesTheCliChangeUntilThatPathIsRemoved(string access, string which)
    {
        await using var world = new World();
        var team = await world.Engine.CreateTeamAsync("Alpha", ct: Ct);
        var ada = await world.Engine.AddMemberAsync(team, "Ada", "grok", Ct);
        var path = Grant(which);
        var patch = access == "readonly"
            ? Patch([path], null, ["pypi.org"])
            : Patch(null, [path], ["pypi.org"]);
        SaveLoosen(world.Db.ConnectionString, ada.Id, patch);

        var refused = await Assert.ThrowsAsync<BusRefusal>(() => world.Engine.UpdateMemberAsync(ada.Id, "claude", "keep", "opus", "default", Ct));
        Assert.Equal("cli_guardrail", refused.Code);
        Assert.Contains($"filesystem: '", refused.Message, StringComparison.Ordinal);
        Assert.Contains("overlaps the implicitly denied", refused.Message, StringComparison.Ordinal);
        Assert.Contains(path, refused.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(Denied, refused.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(("grok", ""), (Row(world.Db, ada.Id).Cli, Row(world.Db, ada.Id).Instructions));
        Assert.Equal(patch.Filesystem!.Readonly ?? patch.Filesystem.Readwrite, (Loosen(world.Db.ConnectionString, ada.Id).Filesystem!.Readonly ?? Loosen(world.Db.ConnectionString, ada.Id).Filesystem!.Readwrite));

        var saved = await world.Engine.UpdateMemberAsync(ada.Id, "claude", "keep", "opus", "default", Ct, removeConflictingGrants: true);
        Assert.Equal(("claude", "keep", "opus"), (saved.Cli, saved.Instructions, saved.Model));
        var left = Loosen(world.Db.ConnectionString, ada.Id);
        Assert.Null(left.Filesystem);
        Assert.Equal(["pypi.org"], left.Network!.AllowHosts);
    }

    [Fact]
    public async Task TheSameCliSavesEvenWhenThatCliWouldAlreadyRefuse()
    {
        await using var world = new World();
        var team = await world.Engine.CreateTeamAsync("Alpha", ct: Ct);
        var ada = await world.Engine.AddMemberAsync(team, "Ada", "claude", Ct);
        SaveLoosen(world.Db.ConnectionString, ada.Id, Patch(null, [Denied]));

        var saved = await world.Engine.UpdateMemberAsync(ada.Id, "claude", "new job", "", "default", Ct);
        Assert.Equal(("claude", "new job"), (saved.Cli, saved.Instructions));
        Assert.Equal([Denied], Loosen(world.Db.ConnectionString, ada.Id).Filesystem!.Readwrite);
    }

    [Fact]
    public async Task ACliWhoseInstallDoesNotOverlapSavesInOneCall()
    {
        await using var world = new World();
        var team = await world.Engine.CreateTeamAsync("Alpha", ct: Ct);
        var ada = await world.Engine.AddMemberAsync(team, "Ada", "claude", Ct);
        SaveLoosen(world.Db.ConnectionString, ada.Id, Patch([Other], null));

        var saved = await world.Engine.UpdateMemberAsync(ada.Id, "grok", "", "", "default", Ct);
        Assert.Equal("grok", saved.Cli);
        Assert.Equal([Other], Loosen(world.Db.ConnectionString, ada.Id).Filesystem!.Readonly);
    }

    [Fact]
    public async Task OnlyTheOverlappingGrantIsRemovedAndACustomAgentUsesItsBaseCli()
    {
        await using var world = new World();
        var mine = world.Store.Duplicate(AgentCli.Claude, "Mine");
        var quiet = world.Store.Duplicate(AgentCli.Grok, "Quiet");
        var team = await world.Engine.CreateTeamAsync("Alpha", ct: Ct);
        var ada = await world.Engine.AddMemberAsync(team, "Ada", "grok", Ct);
        SaveLoosen(world.Db.ConnectionString, ada.Id, Patch([Other], [Child], ["pypi.org"]));

        var refused = await Assert.ThrowsAsync<BusRefusal>(() => world.Engine.UpdateMemberAsync(ada.Id, "Mine", "", "", "default", Ct));
        Assert.Equal("cli_guardrail", refused.Code);
        Assert.Contains(Child, refused.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Other, refused.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("grok", Row(world.Db, ada.Id).Cli);

        var saved = await world.Engine.UpdateMemberAsync(ada.Id, "Mine", "stay", "", "subscription", Ct, removeConflictingGrants: true);
        Assert.Equal(("Mine", "subscription"), (saved.Cli, saved.Credential));
        var left = Loosen(world.Db.ConnectionString, ada.Id);
        Assert.Equal([Other], left.Filesystem!.Readonly);
        Assert.Null(left.Filesystem.Readwrite);
        Assert.Equal(["pypi.org"], left.Network!.AllowHosts);

        // Quiet's base is grok, whose install does not overlap the grant that remains.
        var moved = await world.Engine.UpdateMemberAsync(ada.Id, "Quiet", "", "", "default", Ct);
        Assert.Equal("Quiet", moved.Cli);
        Assert.Equal([Other], Loosen(world.Db.ConnectionString, ada.Id).Filesystem!.Readonly);
        _ = mine;
        _ = quiet;
    }

    [Fact]
    public async Task ReadOnlyAndReadWriteBothCount()
    {
        await using var world = new World();
        var team = await world.Engine.CreateTeamAsync("Alpha", ct: Ct);
        var ada = await world.Engine.AddMemberAsync(team, "Ada", "grok", Ct);
        SaveLoosen(world.Db.ConnectionString, ada.Id, Patch([Child], [Root]));

        var refused = await Assert.ThrowsAsync<BusRefusal>(() => world.Engine.UpdateMemberAsync(ada.Id, "claude", "", "", "default", Ct));
        Assert.Contains(Child, refused.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(Root, refused.Message, StringComparison.OrdinalIgnoreCase);

        await world.Engine.UpdateMemberAsync(ada.Id, "claude", "", "", "default", Ct, removeConflictingGrants: true);
        Assert.Null(Loosen(world.Db.ConnectionString, ada.Id).Filesystem);
        Assert.Equal("claude", Row(world.Db, ada.Id).Cli);
    }

    [Fact]
    public async Task TheRouteWritesNeitherTheCliNorTheLoosenUntilTheFlagStripsTheOneOverlap()
    {
        await using var world = new World();
        var team = await world.Engine.CreateTeamAsync("Alpha", ct: Ct);
        var ada = await world.Engine.AddMemberAsync(team, "Ada", "grok", Ct);
        SaveLoosen(world.Db.ConnectionString, ada.Id, Patch([Other], [Denied], ["pypi.org"]));
        var table = new RouteTable();
        new MemberRoutes(world.Engine, new TerminalHub(new AppEvents())).Register(table);
        var update = table.Find("members.update")!;

        JsonObject Args(bool strip) => new()
        {
            ["memberId"] = ada.Id,
            ["cli"] = "claude",
            ["instructions"] = "keep me",
            ["removeConflictingGrants"] = strip,
        };
        var refused = await Assert.ThrowsAsync<BusRefusal>(() => update.Handler(new RpcArgs(Args(false), ArgErrors.Standard), Ct));
        Assert.Equal("cli_guardrail", refused.Code);
        Assert.Equal("grok", Row(world.Db, ada.Id).Cli);
        Assert.Equal([Other], Loosen(world.Db.ConnectionString, ada.Id).Filesystem!.Readonly);
        Assert.Equal([Denied], Loosen(world.Db.ConnectionString, ada.Id).Filesystem!.Readwrite);

        var saved = await update.Handler(new RpcArgs(Args(true), ArgErrors.Standard), Ct);
        Assert.Equal("claude", saved!["cli"]!.GetValue<string>());
        Assert.Equal("keep me", saved["instructions"]!.GetValue<string>());
        var left = Loosen(world.Db.ConnectionString, ada.Id);
        Assert.Equal([Other], left.Filesystem!.Readonly);
        Assert.Null(left.Filesystem.Readwrite);
        Assert.Equal(["pypi.org"], left.Network!.AllowHosts);
    }

    [Fact]
    public async Task ChangeBase_ChecksTheMembersOnTheAgent_RefusesWithTheDeleteText_ChangesNothing_AndTheFlagAcceptsIt()
    {
        await using var world = new World();
        var mine = NotOfferedAgentTests.OnTheHidden(world.Db, world.Store, "Mine");
        var team = await world.Engine.CreateTeamAsync("Alpha", ct: Ct);
        var ada = await world.Engine.AddMemberAsync(team, "Ada", "Mine", Ct);
        SaveLoosen(world.Db.ConnectionString, ada.Id, Patch([Child], null, ["pypi.org"]));
        var rpc = new AgentProfileRpc(world.Store, new AgentChangeLog(world.Db.ConnectionString));

        // The refusal is the one a member switch to that CLI gives (the text agentProfiles.delete gives for a move).
        var viaSwitch = await Assert.ThrowsAsync<BusRefusal>(() => world.Engine.UpdateMemberAsync(ada.Id, "claude", "", "", "default", Ct));
        var asked = new JsonObject { ["id"] = mine.Id, ["baseCli"] = "claude", ["defaultModel"] = "m1" };
        var refused = await Assert.ThrowsAsync<RpcException>(() => rpc.DispatchAsync("agentProfiles.changeBase", asked, Ct));
        Assert.Equal("cli_guardrail", refused.Code);
        Assert.Contains("overlaps the implicitly denied", refused.Message, StringComparison.Ordinal);
        Assert.Contains("overlaps the implicitly denied", viaSwitch.Message, StringComparison.Ordinal);
        Assert.Contains("Alpha/Ada", refused.Message, StringComparison.Ordinal);
        Assert.Equal(AgentCli.GrokUnified, world.Store.CliOf("Mine"));
        Assert.Equal("", world.Store.Get("Mine")!.DefaultModel);
        Assert.Equal([Child], Loosen(world.Db.ConnectionString, ada.Id).Filesystem!.Readonly);

        asked["removeConflictingGrants"] = true;
        var done = (await rpc.DispatchAsync("agentProfiles.changeBase", asked, Ct))!.AsObject();
        Assert.Equal("claude", (string?)done["baseCli"]);
        Assert.Equal("Mine", (string?)done["name"]);
        Assert.Equal(AgentCli.Claude, world.Store.CliOf("Mine"));
        Assert.Equal("Mine", Row(world.Db, ada.Id).Cli);
        var left = Loosen(world.Db.ConnectionString, ada.Id);
        Assert.Null(left.Filesystem);
        Assert.Equal(["pypi.org"], left.Network!.AllowHosts);
    }

    [Fact]
    public async Task OneConflictMovesNobodyUntilTheFlagStripsOnlyThoseGrants()
    {
        await using var world = new World();
        var mine = world.Store.Duplicate(AgentCli.Claude, "Mine");
        var team = await world.Engine.CreateTeamAsync("Alpha", ct: Ct);
        var manager = world.Db.OpenStore().MemberRows(team).Single(m => m.Role == "manager");
        await world.Engine.UpdateMemberAsync(manager.Id, "Mine", "", "", "default", Ct);
        var ada = await world.Engine.AddMemberAsync(team, "Ada", "Mine", Ct);
        var bea = await world.Engine.AddMemberAsync(team, "Bea", "Mine", Ct);
        SaveLoosen(world.Db.ConnectionString, manager.Id, Patch(null, [Root]));
        SaveLoosen(world.Db.ConnectionString, ada.Id, Patch([Child], null, ["pypi.org"]));
        SaveLoosen(world.Db.ConnectionString, bea.Id, Patch(null, [Other], ["pypi.org"]));
        var rpc = new AgentProfileRpc(world.Store, new AgentChangeLog(world.Db.ConnectionString));

        var refused = await Assert.ThrowsAsync<RpcException>(() => rpc.DispatchAsync("agentProfiles.delete",
            new JsonObject { ["id"] = mine.Id, ["moveToBase"] = true }, Ct));
        Assert.Equal("cli_guardrail", refused.Code);
        Assert.Contains("Alpha/Manager (Manager)", refused.Message, StringComparison.Ordinal);
        Assert.Contains("Alpha/Ada", refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Alpha/Bea", refused.Message, StringComparison.Ordinal);
        Assert.Contains(Root, refused.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(Child, refused.Message, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(world.Store.Get(mine.Id));
        Assert.All(world.Db.OpenStore().MemberRows(team), m => Assert.Equal("Mine", m.Cli));
        Assert.Equal([Root], Loosen(world.Db.ConnectionString, manager.Id).Filesystem!.Readwrite);
        Assert.Equal([Child], Loosen(world.Db.ConnectionString, ada.Id).Filesystem!.Readonly);
        Assert.Equal([Other], Loosen(world.Db.ConnectionString, bea.Id).Filesystem!.Readwrite);

        var done = await rpc.DispatchAsync("agentProfiles.delete",
            new JsonObject { ["id"] = mine.Id, ["moveToBase"] = true, ["removeConflictingGrants"] = true }, Ct);
        Assert.True(done!["deleted"]!.GetValue<bool>());
        Assert.Null(world.Store.Get(mine.Id));
        Assert.All(world.Db.OpenStore().MemberRows(team), m => Assert.Equal("claude", m.Cli));
        Assert.Null(Loosen(world.Db.ConnectionString, manager.Id).Filesystem);
        var adaLeft = Loosen(world.Db.ConnectionString, ada.Id);
        Assert.Null(adaLeft.Filesystem);
        Assert.Equal(["pypi.org"], adaLeft.Network!.AllowHosts);
        var beaLeft = Loosen(world.Db.ConnectionString, bea.Id);
        Assert.Equal([Other], beaLeft.Filesystem!.Readwrite);
        Assert.Equal(["pypi.org"], beaLeft.Network!.AllowHosts);
    }
}
