using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Agents;
using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Provenance;
using Yawble.Core.Link;
using Yawble.Core.Tests.Launch;

namespace Yawble.Core.Tests.Agents;

/// <summary>
/// The computer policy's default as the start of the pickers (a new team's Manager, an agent's shown default model), with a
/// saved choice never replaced, and "Not allowed by Acme" on the items the policy leaves out.
/// </summary>
public sealed class PolicyDefaultsTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Inst = "inst_Aa1Bb2Cc3";

    private readonly string _dir = Directory.CreateTempSubdirectory("policydefaults").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private PolicyView View(string settings)
    {
        var store = new ComputerPolicyStore(_dir, () => Inst);
        store.Save(new AppliedComputerPolicy
        {
            InstanceId = Inst, Org = "org_1", OrgName = "Acme", Version = 1,
            Settings = JsonNode.Parse(settings)!.AsObject(), Issued = "2026-12-08T12:00:00.0000000Z",
            Applied = DateTimeOffset.UtcNow, BundleId = "bnd_1",
        });
        return new PolicyView(store);
    }

    private static Func<string?> DefaultAgentOf(PolicyView v) =>
        () => v.Default() is { } d && v.IsModelAllowed(d.Agent, d.Model) ? d.Agent : null;

    private const string Policy = """
        {"agents.allowed":{"codex":["gpt-6.1-sol"],"claude":["*"]},"agents.default":{"agent":"codex","model":"gpt-6.1-sol"}}
        """;

    [Fact]
    public async Task ANewTeamsManagerStartsOnThePolicyDefault_ASavedChoiceIsNeverReplaced()
    {
        await using var kit = await LaunchKit.StartAsync();
        Assert.Equal("claude", (await kit.Bus.TeamDefaultsAsync(Ct)).Manager.Cli); // no policy: the built-in start
        kit.Bus.PolicyDefaultAgent = DefaultAgentOf(View(Policy));
        Assert.Equal("codex", (await kit.Bus.TeamDefaultsAsync(Ct)).Manager.Cli);

        await kit.Bus.SetTeamDefaultsAsync(new Yawble.Core.Bus.ManagerDefault("Boss", "claude"), null, null, null, Ct);
        var saved = (await kit.Bus.TeamDefaultsAsync(Ct)).Manager;
        Assert.Equal(("Boss", "claude"), (saved.Name, saved.Cli)); // the person's own choice stands
    }

    [Fact]
    public async Task ADefaultTheListRefusesIsNotUsed()
    {
        await using var kit = await LaunchKit.StartAsync();
        kit.Bus.PolicyDefaultAgent = DefaultAgentOf(View("""{"agents.allowed":{"claude":["*"]},"agents.default":{"agent":"codex","model":"gpt-5"}}"""));
        Assert.Equal("claude", (await kit.Bus.TeamDefaultsAsync(Ct)).Manager.Cli);
    }

    [Fact]
    public async Task TheShownDefaultModelIsThePolicys_OnlyWhereNoneIsSaved_AndNothingIsStored()
    {
        await using var kit = await LaunchKit.StartAsync();
        var view = View(Policy);
        var rpc = new AgentInfoRpc(kit.Launcher, kit.Defaults, new ModelCatalog(), kit.Clis, kit.Records,
            new SqliteMemberDirectory(kit.Db.ConnectionString), new NoTerminal()) { PolicyOf = () => view };
        using (Actor.Use(Actor.Window))
        {
            var shown = await rpc.DispatchAsync("agents.defaultModels", null, Ct);
            Assert.Equal("gpt-6.1-sol", shown!["codex"]!.GetValue<string>());
            Assert.Equal("", kit.Defaults.Get(AgentCli.Codex)); // not rewritten

            await rpc.DispatchAsync("agents.setDefaultModel", new JsonObject { ["cli"] = "codex", ["model"] = "gpt-6.1-mini" }, Ct);
            shown = await rpc.DispatchAsync("agents.defaultModels", null, Ct);
            Assert.Equal("gpt-6.1-mini", shown!["codex"]!.GetValue<string>()); // a saved choice wins, even one the list refuses
        }
    }

    [Fact]
    public async Task ModelItemsTheListRefusesSayNotAllowedByTheOrg()
    {
        await using var kit = await LaunchKit.StartAsync();
        var view = View(Policy);
        var rpc = new AgentInfoRpc(kit.Launcher, kit.Defaults, new ModelCatalog(), kit.Clis, kit.Records,
            new SqliteMemberDirectory(kit.Db.ConnectionString), new NoTerminal()) { PolicyOf = () => view };
        using (Actor.Use(Actor.Window))
        {
            var codex = await rpc.DispatchAsync("agents.models", new JsonObject { ["cli"] = "codex" }, Ct);
            Assert.Null(codex!["notAllowed"]);
            var items = codex["items"]!.AsArray().Select(i => i!.AsObject()).ToList();
            Assert.NotEmpty(items);
            foreach (var i in items)
                Assert.Equal(i["model"]!.GetValue<string>() == "gpt-6.1-sol" ? null : "Not allowed by Acme", i["notAllowed"]?.GetValue<string>());

            var grok = await rpc.DispatchAsync("agents.models", new JsonObject { ["cli"] = "grok" }, Ct);
            Assert.Equal("Not allowed by Acme", grok!["notAllowed"]!.GetValue<string>());
        }

        var free = new AgentInfoRpc(kit.Launcher, kit.Defaults, new ModelCatalog(), kit.Clis, kit.Records,
            new SqliteMemberDirectory(kit.Db.ConnectionString), new NoTerminal());
        using (Actor.Use(Actor.Window))
            Assert.Null((await free.DispatchAsync("agents.models", new JsonObject { ["cli"] = "grok" }, Ct))!["notAllowed"]);
    }

    private sealed class NoTerminal : IUpdateTerminal
    {
        public void Open(string title, IReadOnlyList<string> command) => throw new PlatformNotSupportedException();
    }
}
