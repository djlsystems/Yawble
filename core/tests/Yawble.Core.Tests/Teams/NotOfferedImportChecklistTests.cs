using Yawble.Core.Storage;
using Yawble.Core.Agents;
using Yawble.Core.Agents.Profiles;
using Yawble.Core.Bus;
using Yawble.Core.Policy;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Agents;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// An import's dependency check and the Ready checklist, for the agent that is not offered: who uses it and the notice, on every
/// system, whether or not grok is installed here; never an install or a sign-in. The computer is a FakeDependencyProbe.
/// </summary>
public class NotOfferedImportChecklistTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Notice = "Yawble does not offer Grok 2.x yet. Switch to Grok Build (xAI), which uses Grok 1.0.x.";

    public static TheoryData<bool, bool> Computers => new() { { false, false }, { true, false }, { true, true } };

    [Theory]
    [MemberData(nameof(Computers))]
    public void TheDependencyCheck_NamesWhoUsesIt_AndTheNotice_InstalledOrNot(bool installed, bool signedIn)
    {
        var probe = new FakeDependencyProbe();
        if (installed) probe.InstalledClis.Add("grok-unified");
        if (signedIn) probe.SignedInClis.Add("grok-unified");
        var needs = new TeamNeeds { Agents = [new() { Member = "Ada", Cli = "grok-unified", Model = "grok-4.7" }, new() { Member = "Bo", Cli = "Grok-Unified" }] };
        var one = new TeamNeeds { Agents = [new() { Member = "Ada", Cli = "grok-unified" }] };

        var missing = Assert.Single(TeamDependencyCheck.Run(needs, probe).Missing);
        Assert.Equal(TeamDependencyCheck.Cli, missing.Kind);
        Assert.Equal("Ada, Bo use Grok (unified). " + Notice, missing.Fix);
        Assert.Equal("Ada uses Grok (unified). " + Notice, Assert.Single(TeamDependencyCheck.Run(one, probe).Missing).Fix);
        Assert.DoesNotContain("install the", missing.Fix);
        Assert.DoesNotContain("sign in", missing.Fix);
        // Neither the model nor the sign-in of an agent that is not offered is asked about.
        Assert.DoesNotContain(probe.Asked, q => q.StartsWith("signin:") || q.StartsWith("cli:"));
    }

    [Fact]
    public void AnOfferedAgent_IsCheckedAsBefore()
    {
        var needs = new TeamNeeds { Agents = [new() { Member = "Ada", Cli = "grok" }] };
        Assert.Equal("install the grok CLI (Ada uses it)", Assert.Single(TeamDependencyCheck.Run(needs, new FakeDependencyProbe()).Missing).Fix);
    }

    [Theory]
    [MemberData(nameof(Computers))]
    public void TheChecklistItemFromAnImport_IsAMissingCli_WithWhoAndTheNotice(bool installed, bool signedIn)
    {
        var probe = new FakeDependencyProbe();
        if (installed) probe.InstalledClis.Add("grok-unified");
        if (signedIn) probe.SignedInClis.Add("grok-unified");
        var needs = new TeamNeeds { Agents = [new() { Member = "Ada", Cli = "grok-unified" }, new() { Member = "Bo", Cli = "grok-unified" }] };
        var item = Assert.Single(TeamReadyChecklist.Items(needs, probe, 0, envToSet: []));
        Assert.Equal((TeamReadyChecklist.CliMissing, "grok-unified"), (item.Kind, item.Name));
        Assert.Equal("Ada, Bo use Grok (unified). " + Notice, item.Fails);
        Assert.Equal("switch to Grok Build (xAI)", item.Fix);
    }

    [Theory]
    [InlineData(TeamReadyChecklist.CliMissing, "Ada cannot run: the grok-unified CLI is not installed", "install the grok-unified CLI")]
    [InlineData(TeamReadyChecklist.SignIn, "Ada cannot run: the grok-unified CLI is not signed in", "sign in to the grok-unified CLI")]
    public async Task AnItemStoredBeforeTheChange_ReadsWithTheNewWords_AndClosesWhenNoMemberUsesTheAgent(string kind, string fails, string fix)
    {
        using var db = new TempDb();
        await using var bus = new BusEngine(db.OpenStore(), new UnavailableRunner(), new BusOptions { IdleOffer = false });
        await bus.StartAsync(Ct);
        var team = await bus.CreateTeamAsync("Alpha", ct: Ct);
        var other = await bus.CreateTeamAsync("Beta", ct: Ct);
        var ada = await bus.AddMemberAsync(team, "Ada", "grok-unified", Ct);
        await bus.AddMemberAsync(other, "Cy", "grok-unified", Ct); // another team's member does not keep it open
        var probe = new FakeDependencyProbe();
        probe.InstalledClis.Add("grok-unified");
        probe.SignedInClis.Add("grok-unified"); // installed and signed in here: the old item would have closed
        bus.ReadyChecklist.Probe = probe;
        bus.ReadyChecklist.Write(team, [new ReadyItem(kind, "grok-unified", fails, fix)]);

        var item = Assert.Single(bus.ReadyChecklist.Read(team));
        Assert.Equal((TeamReadyChecklist.CliMissing, "grok-unified"), (item.Kind, item.Name));
        Assert.Equal("Ada uses Grok (unified). " + Notice, item.Fails);
        Assert.DoesNotContain("install", item.Fix);
        Assert.DoesNotContain("sign in", item.Fix);

        await bus.UpdateMemberAsync(ada.Id, "grok", "", "", "default", Ct);
        Assert.Empty(bus.ReadyChecklist.Read(team));
        Assert.Single(bus.ReadyChecklist.Stored(team)); // the row stays until the checklist is written again; it is only no longer open
    }

    [Fact]
    public async Task TheManagerCountsAsAUser_AndAnOfferedAgentItemIsLeftAlone()
    {
        using var db = new TempDb();
        await using var bus = new BusEngine(db.OpenStore(), new UnavailableRunner(), new BusOptions { IdleOffer = false });
        await bus.StartAsync(Ct);
        var team = await bus.CreateTeamAsync("Alpha", ct: Ct);
        var manager = (await bus.AllMemberRowsAsync(Ct)).Single(m => m.Team == "Alpha" && m.Role == "manager");
        await bus.UpdateMemberAsync(manager.Id, "grok-unified", "", "", "default", Ct);
        await bus.AddMemberAsync(team, "Ada", "claude", Ct);
        var probe = new FakeDependencyProbe();
        bus.ReadyChecklist.Probe = probe;
        bus.ReadyChecklist.Write(team, [
            new ReadyItem(TeamReadyChecklist.CliMissing, "grok-unified", "x", "y"),
            new ReadyItem(TeamReadyChecklist.CliMissing, "claude", "Ada cannot run: the claude CLI is not installed", "install the claude CLI")]);
        var open = bus.ReadyChecklist.Read(team);
        Assert.Equal(2, open.Count);
        Assert.Equal($"{manager.Name} uses Grok (unified). {Notice}", open.Single(i => i.Name == "grok-unified").Fails);
        Assert.Equal("install the claude CLI", open.Single(i => i.Name == "claude").Fix);
    }

    // ---------------------------------------------------------------- custom agents of this computer

    private const string MyGrokUse = "Ada uses My Grok, which is based on Grok (unified). " + Notice;

    /// <summary>This computer has My Grok (based on the agent that is not offered) and My Claude (based on Claude Code).</summary>
    private static (AgentProfileStore Store, AgentProfile MyGrok) CustomAgents(TempDb db)
    {
        var store = new AgentProfileStore(db.ConnectionString, new AgentChangeLog(db.ConnectionString));
        store.Duplicate(AgentCli.Claude, "My Claude");
        return (store, NotOfferedAgentTests.OnTheHidden(db, store, "My Grok"));
    }

    private static TeamNeeds Needs(params (string Member, string Cli)[] agents) =>
        new() { Agents = [.. agents.Select(a => new TeamAgentNeed { Member = a.Member, Cli = a.Cli, Model = "m-1" })] };

    [Theory]
    [MemberData(nameof(Computers))]
    public void ACustomAgentOnTheHiddenBase_IsNamedWithItsBaseAndTheNotice_InTheCheckAndTheChecklist(bool installed, bool signedIn)
    {
        using var db = new TempDb();
        var probe = new FakeDependencyProbe { Agents = CustomAgents(db).Store };
        if (installed) probe.InstalledClis.Add("grok-unified");
        if (signedIn) probe.SignedInClis.Add("grok-unified");

        var missing = Assert.Single(TeamDependencyCheck.Run(Needs(("Ada", "my grok")), probe).Missing);
        Assert.Equal((TeamDependencyCheck.Cli, "My Grok", MyGrokUse), (missing.Kind, missing.Name, missing.Fix));
        var item = Assert.Single(TeamReadyChecklist.Items(Needs(("Ada", "My Grok")), probe, 0, envToSet: []));
        Assert.Equal((TeamReadyChecklist.CliMissing, "My Grok", MyGrokUse), (item.Kind, item.Name, item.Fails));
        Assert.Equal("switch to Grok Build (xAI)", item.Fix);
        Assert.DoesNotContain(probe.Asked, q => q.StartsWith("signin:") || q.StartsWith("cli:") || q.StartsWith("model:"));

        // Beside the built-in it is based on, each is its own item.
        Assert.Equal(["Bo uses Grok (unified). " + Notice, MyGrokUse],
            TeamDependencyCheck.Run(Needs(("Bo", "grok-unified"), ("Ada", "My Grok")), probe).Missing.Select(m => m.Fix));
    }

    [Theory]
    [InlineData(TeamReadyChecklist.CliMissing, "Ada cannot run: the My Grok CLI is not installed", "install the My Grok CLI")]
    [InlineData(TeamReadyChecklist.SignIn, "Ada cannot run: the My Grok CLI is not signed in", "sign in to the My Grok CLI")]
    [InlineData(TeamReadyChecklist.CliMissing, MyGrokUse, "switch to Grok Build (xAI)")]
    public async Task ACustomAgentsStoredItem_IsOpenWhileAMemberUsesIt_AndClosesWhenNoneDoes(string kind, string fails, string fix)
    {
        using var db = new TempDb();
        var (store, _) = CustomAgents(db);
        await using var bus = new BusEngine(db.OpenStore(), new UnavailableRunner(), new BusOptions { IdleOffer = false }) { AgentResolver = store };
        await bus.StartAsync(Ct);
        var team = await bus.CreateTeamAsync("Alpha", ct: Ct);
        var ada = await bus.AddMemberAsync(team, "Ada", "My Grok", Ct);
        bus.ReadyChecklist.Probe = new FakeDependencyProbe { Agents = store };
        bus.ReadyChecklist.Write(team, [new ReadyItem(kind, "My Grok", fails, fix)]);

        var item = Assert.Single(bus.ReadyChecklist.Read(team));
        Assert.Equal((TeamReadyChecklist.CliMissing, "My Grok", MyGrokUse, "switch to Grok Build (xAI)"), (item.Kind, item.Name, item.Fails, item.Fix));

        await bus.UpdateMemberAsync(ada.Id, "claude", "", "", "default", Ct);
        Assert.Empty(bus.ReadyChecklist.Read(team));
    }

    [Fact]
    public async Task AfterChangeBase_TheHiddenAgentItemCloses_AlsoWhenTheNewBaseIsNotInstalled_OrTheAgentIsDeleted()
    {
        using var db = new TempDb();
        var (store, mine) = CustomAgents(db);
        await using var bus = new BusEngine(db.OpenStore(), new UnavailableRunner(), new BusOptions { IdleOffer = false }) { AgentResolver = store };
        await bus.StartAsync(Ct);
        var team = await bus.CreateTeamAsync("Alpha", ct: Ct);
        await bus.AddMemberAsync(team, "Ada", "My Grok", Ct);
        bus.ReadyChecklist.Probe = new FakeDependencyProbe { Agents = store }; // nothing is installed
        bus.ReadyChecklist.Write(team, [new ReadyItem(TeamReadyChecklist.CliMissing, "My Grok", MyGrokUse, "switch to Grok Build (xAI)")]);
        Assert.Single(bus.ReadyChecklist.Read(team));

        store.CliInstallFor = id => CliInstall.Missing(TargetOsExtensions.Host, TestTemp.Root, id);
        store.ChangeBase(mine.Id, AgentCli.Grok, null);
        Assert.Empty(bus.ReadyChecklist.Read(team));
        store.Delete(mine.Id);
        Assert.Empty(bus.ReadyChecklist.Read(team));
    }

    [Fact]
    public void AnotherCustomAgent_IsCheckedByItsBaseCli_TogetherWithTheMembersOnTheBuiltIn()
    {
        using var db = new TempDb();
        var probe = new FakeDependencyProbe { Agents = CustomAgents(db).Store };
        var needs = Needs(("Ada", "My Claude"), ("Bo", "claude"));

        var missing = Assert.Single(TeamDependencyCheck.Run(needs, probe).Missing);
        Assert.Equal((TeamDependencyCheck.Cli, "claude", "install the claude CLI (Ada, Bo use it)"), (missing.Kind, missing.Name, missing.Fix));
        var item = Assert.Single(TeamReadyChecklist.Items(needs, probe, 0, envToSet: []));
        Assert.Equal(("claude", "Ada, Bo cannot run: the claude CLI is not installed"), (item.Name, item.Fails));

        probe.InstalledClis.Add("claude");
        Assert.Equal("sign in to the claude CLI (Ada, Bo use it)", Assert.Single(TeamDependencyCheck.Run(needs, probe).Missing).Fix);
        var signIn = Assert.Single(TeamReadyChecklist.Items(needs, probe, 0, envToSet: []));
        Assert.Equal((TeamReadyChecklist.SignIn, "claude"), (signIn.Kind, signIn.Name));

        probe.SignedInClis.Add("claude");
        Assert.True(TeamDependencyCheck.Run(needs, probe).Ready);
        Assert.Empty(TeamReadyChecklist.Items(needs, probe, 0, envToSet: []));
        Assert.DoesNotContain(probe.Asked, q => q.Contains("My Claude"));

        // The model is asked of the base CLI, by its id: a list kept by CLI does not refuse the custom agent's name.
        Assert.True(TeamDependencyCheck.Run(needs, probe, modelKnown: (cli, model) => cli == "claude" && model == "m-1").Ready);
        probe.UnknownModels.Add(("claude", "m-1"));
        Assert.StartsWith("the claude CLI here does not offer the model m-1", Assert.Single(TeamDependencyCheck.Run(needs, probe).Missing).Fix);
    }

    [Fact]
    public void AnotherCustomAgentsStoredItem_IsReadByItsBaseCli()
    {
        using var db = new TempDb();
        var probe = new FakeDependencyProbe { Agents = CustomAgents(db).Store };
        var list = new TeamReadyChecklist(db.ConnectionString) { Probe = probe };
        var team = db.OpenStore().CreateTeam("Alpha");
        using (var c = Db.Open(db.ConnectionString))
            c.Exec("INSERT INTO members (team_id, name, role, cli, created_at) VALUES ($t, 'Ada', 'member', 'My Claude', '2026-12-30T00:00:00Z');", ("$t", team));
        list.Write(team, [new ReadyItem(TeamReadyChecklist.CliMissing, "My Claude", "Ada cannot run: the My Claude CLI is not installed", "install the My Claude CLI")]);
        var item = Assert.Single(list.Read(team));
        Assert.Equal(("claude", "Ada cannot run: the claude CLI is not installed", "install the claude CLI"), (item.Name, item.Fails, item.Fix));
        probe.InstalledClis.Add("claude");
        Assert.Empty(list.Read(team));
    }

    [Fact]
    public void ANameThisComputerDoesNotKnow_IsAsBefore()
    {
        using var db = new TempDb();
        var probe = new FakeDependencyProbe { Agents = CustomAgents(db).Store };
        Assert.Equal("install the Her Grok CLI (Ada uses it)", Assert.Single(TeamDependencyCheck.Run(Needs(("Ada", "Her Grok")), probe).Missing).Fix);
        var item = Assert.Single(TeamReadyChecklist.Items(Needs(("Ada", "Her Grok")), probe, 0, envToSet: []));
        Assert.Equal(("Her Grok", "Ada cannot run: the Her Grok CLI is not installed", "install the Her Grok CLI"), (item.Name, item.Fails, item.Fix));
    }

    [Fact]
    public void TheRealProbe_IsAskedForTheBaseCli_NeverForTheCustomName()
    {
        using var db = new TempDb();
        var asked = new List<string>();
        var probe = new DependencyProbe(detectedCli: id =>
        {
            asked.Add(id);
            return id == "claude" ? new DetectedCli(id, true, null, null, "2", "other", [], [], [], "") : null;
        }, agents: CustomAgents(db).Store);
        var missing = Assert.Single(TeamDependencyCheck.Run(Needs(("Ada", "My Claude")), probe).Missing);
        Assert.Equal((TeamDependencyCheck.SignIn, "claude"), (missing.Kind, missing.Name)); // found, with no sign-in known
        Assert.All(asked, id => Assert.Equal("claude", id));
    }

    [Fact]
    public async Task Antigravity_HasItsOwnNoticeAndFix_InTheCheckAndTheChecklist_AndClosesOnceNoMemberUsesIt()
    {
        using var db = new TempDb();
        var store = CustomAgents(db).Store;
        var mine = NotOfferedAgentTests.OnTheHidden(db, store, "My Agy", "antigravity");
        var probe = new FakeDependencyProbe { Agents = store };
        const string agyNotice = "Yawble does not support Antigravity.";
        string[] uses = ["Ada uses Antigravity. " + agyNotice, "Bo uses My Agy, which is based on Antigravity. " + agyNotice];
        var needs = Needs(("Ada", "Antigravity"), ("Bo", "my agy"));

        Assert.Equal(uses, TeamDependencyCheck.Run(needs, probe).Missing.Select(m => m.Fix));
        var items = TeamReadyChecklist.Items(needs, probe, 0, envToSet: []);
        Assert.Equal(uses, items.Select(i => i.Fails));
        Assert.All(items, i => Assert.Equal((TeamReadyChecklist.CliMissing, "choose another agent"), (i.Kind, i.Fix)));
        Assert.DoesNotContain(probe.Asked, q => q.StartsWith("signin:") || q.StartsWith("cli:") || q.StartsWith("model:"));

        await using var bus = new BusEngine(db.OpenStore(), new UnavailableRunner(), new BusOptions { IdleOffer = false }) { AgentResolver = store };
        await bus.StartAsync(Ct);
        var team = await bus.CreateTeamAsync("Alpha", ct: Ct);
        var ada = await bus.AddMemberAsync(team, "Ada", "antigravity", Ct);
        await bus.AddMemberAsync(team, "Bo", "My Agy", Ct);
        bus.ReadyChecklist.Probe = probe;
        bus.ReadyChecklist.Write(team, items);
        Assert.Equal(uses.Order(), bus.ReadyChecklist.Read(team).Select(i => i.Fails).Order());

        await bus.UpdateMemberAsync(ada.Id, "claude", "", "", "default", Ct);
        // The custom agent moved to another base: its stored notice no longer holds, though the new CLI is not installed here.
        store.CliInstallFor = id => CliInstall.Missing(TargetOsExtensions.Host, TestTemp.Root, id);
        store.ChangeBase(mine.Id, AgentCli.Claude, null);
        Assert.Empty(bus.ReadyChecklist.Read(team));
    }

    [Fact]
    public void WithNoMemberNames_TheAgentIsNamedOnce()
    {
        using var db = new TempDb();
        var probe = new FakeDependencyProbe { Agents = CustomAgents(db).Store };
        Assert.Equal("Members of this team use Grok (unified). " + Notice, Assert.Single(TeamDependencyCheck.Run(Needs(("", "grok-unified")), probe).Missing).Fix);
        Assert.Equal("Members of this team use My Grok, which is based on Grok (unified). " + Notice,
            Assert.Single(TeamReadyChecklist.Items(Needs(("", "My Grok")), probe, 0, envToSet: [])).Fails);
    }
}
