using Yawble.Core.Bus;
using Yawble.Core.Policy;
using Yawble.Core.Teams;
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
}
