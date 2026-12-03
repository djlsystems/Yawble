using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Agents;
using Yawble.Core.Bus;
using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Launch;

namespace Yawble.Core.Tests.Agents;

/// <summary>
/// A stored model name the agent no longer offers: the run uses the agent's default instead, says so in the log and on
/// the thread, and the stale name reaches neither the CLI nor the gateway. Fakes only: no real CLI is run.
/// </summary>
public sealed class StaleModelTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeListing(params string[] models) : ICliModelListing
    {
        public Task<IReadOnlyList<string>?> ListAsync(AgentCli cli, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>?>(cli == AgentCli.Grok ? models : null);
    }

    private sealed class FakeSettings(string? model) : ICliModelSettings
    {
        public int Calls { get; private set; }

        public string? DefaultModel(AgentCli cli)
        {
            Calls++;
            return model;
        }
    }

    private sealed class NoTerminal : IUpdateTerminal
    {
        public void Open(string title, IReadOnlyList<string> command) => throw new InvalidOperationException("no terminal in tests");
    }

    private static Func<string, bool> Offers(params string[] models) => m => models.Contains(m);

    // ------------------------------------------------------------------ the resolution

    [Fact]
    public void An_unknown_member_model_falls_back_to_the_agents_default_and_names_what_it_replaced()
    {
        var r = AgentModels.Resolve("grok-4-fast", "grok-4.7", () => null, Offers("grok-4.7", "grok-4.6"));
        Assert.Equal(new ModelResolution("grok-4.7", ModelSources.Agent, "grok-4-fast"), r);
        Assert.Equal("The model grok-4-fast is no longer offered by Grok; this run uses the agent's default (grok-4.7).",
            AgentModels.ReplacedNote(r, AgentCli.Grok));
    }

    [Fact]
    public void An_unknown_agent_default_falls_back_to_the_settings_model_then_the_clis_own()
    {
        var settings = new FakeSettings("grok-4.6");
        var viaSettings = AgentModels.Resolve(null, "grok-4-fast", () => settings.DefaultModel(AgentCli.Grok), Offers("grok-4.6"));
        Assert.Equal(new ModelResolution("grok-4.6", ModelSources.Settings, "grok-4-fast"), viaSettings);
        Assert.Equal("The model grok-4-fast is no longer offered by Grok; this run uses the model your Grok settings name (grok-4.6).",
            AgentModels.ReplacedNote(viaSettings, AgentCli.Grok));

        // Member, agent and settings all stale: the CLI's own default; the member's name is the one reported.
        var viaCli = AgentModels.Resolve("grok-3", "grok-4-fast", () => "grok-2", Offers("grok-4.7"));
        Assert.Equal(new ModelResolution("", ModelSources.Cli, "grok-3"), viaCli);
        Assert.Equal("The model grok-3 is no longer offered by Grok; this run uses the CLI's default.", AgentModels.ReplacedNote(viaCli, AgentCli.Grok));
    }

    [Fact]
    public void An_empty_name_is_no_stale_name_and_resolves_as_before()
    {
        Assert.Equal(new ModelResolution("grok-4.7", ModelSources.Agent), AgentModels.Resolve("", "grok-4.7", () => null, Offers("grok-4.7")));
        Assert.Equal(new ModelResolution("grok-4.7", ModelSources.Agent), AgentModels.Resolve("  ", "grok-4.7", () => null, Offers("grok-4.7")));
        Assert.Equal(new ModelResolution("", ModelSources.Cli), AgentModels.Resolve(null, null, () => null, Offers()));
    }

    [Fact]
    public void A_known_name_is_kept_and_nothing_below_it_is_read()
    {
        var settings = new FakeSettings("grok-4.6");
        var r = AgentModels.Resolve(" grok-4.7 ", "grok-4-fast", () => settings.DefaultModel(AgentCli.Grok), Offers("grok-4.7"));
        Assert.Equal(new ModelResolution("grok-4.7", ModelSources.Member), r);
        Assert.Null(r.Replaced);
        Assert.Equal(0, settings.Calls);
    }

    // ------------------------------------------------------------------ what the agent offers

    [Fact]
    public async Task With_the_clis_own_listing_a_name_outside_it_is_not_offered_and_without_one_only_retired_names_are_refused()
    {
        var listed = await new ModelCatalog(new FakeListing("grok-4.7", "grok-4.6")).OfferedAsync(AgentCli.Grok, Ct);
        Assert.True(listed("grok-4.7"));
        Assert.False(listed("grok-4.5")); // only built in: the CLI does not list it
        Assert.False(listed("grok-4.9-gone"));
        Assert.False(listed("grok-4-fast"));

        // No listing (Claude has none): any other name stands, a custom one too; a retired one never.
        var claude = await new ModelCatalog(new FakeListing()).OfferedAsync(AgentCli.Claude, Ct);
        Assert.True(claude("claude-some-custom-name"));
        var grokUnlisted = await new ModelCatalog().OfferedAsync(AgentCli.Grok, Ct);
        Assert.True(grokUnlisted("grok-custom"));
        Assert.False(grokUnlisted("grok-4-fast"));
    }

    [Fact]
    public async Task A_name_only_the_cli_settings_name_is_not_offered_when_the_cli_does_not_list_it()
    {
        var offered = await new ModelCatalog(new FakeListing("grok-4.7"), new FakeSettings("grok-4.9-gone")).OfferedAsync(AgentCli.Grok, Ct);
        Assert.False(offered("grok-4.9-gone"));
        Assert.True(offered("grok-4.7"));

        var r = AgentModels.Resolve("grok-4.9-gone", "grok-4.7", () => "grok-4.9-gone", offered);
        Assert.Equal(new ModelResolution("grok-4.7", ModelSources.Agent, "grok-4.9-gone"), r);
    }

    [Fact]
    public async Task A_settings_name_the_cli_lists_stays_offered_and_is_the_runs_model()
    {
        var offered = await new ModelCatalog(new FakeListing("grok-4.7", "grok-4.6"), new FakeSettings("grok-4.6")).OfferedAsync(AgentCli.Grok, Ct);
        Assert.True(offered("grok-4.6"));
        Assert.Equal(new ModelResolution("grok-4.6", ModelSources.Settings), AgentModels.Resolve(null, null, () => "grok-4.6", offered));
    }

    [Fact]
    public async Task A_stale_settings_name_and_a_stale_agent_default_leave_the_clis_own_default()
    {
        var offered = await new ModelCatalog(new FakeListing("grok-4.7"), new FakeSettings("grok-4.9-gone")).OfferedAsync(AgentCli.Grok, Ct);
        var r = AgentModels.Resolve(null, "grok-4.8-gone", () => "grok-4.9-gone", offered);
        Assert.Equal(new ModelResolution("", ModelSources.Cli, "grok-4.8-gone"), r);
    }

    [Fact]
    public async Task Agents_models_leaves_out_a_settings_name_the_cli_does_not_list()
    {
        await using var kit = await LaunchKit.StartAsync();
        var rpc = new AgentInfoRpc(kit.Launcher, kit.Defaults, new ModelCatalog(new FakeListing("grok-4.7"), new FakeSettings("grok-4.9-gone")),
            kit.Clis, kit.Records, new SqliteMemberDirectory(kit.Db.ConnectionString), new NoTerminal());
        var grok = await rpc.DispatchAsync("agents.models", new JsonObject { ["cli"] = "grok" }, Ct);
        // The picker shows a stored grok-4.9-gone as "(no longer offered)": listed, and not among the models.
        Assert.True(grok!["listed"]!.GetValue<bool>());
        Assert.Equal(["grok-4.7"], grok["models"]!.AsArray().Select(m => m!.GetValue<string>()));
    }

    [Fact]
    public async Task Agents_models_says_whether_the_cli_listed_and_which_names_are_retired()
    {
        await using var kit = await LaunchKit.StartAsync();
        var rpc = new AgentInfoRpc(kit.Launcher, kit.Defaults, new ModelCatalog(new FakeListing("grok-4.7")), kit.Clis, kit.Records,
            new SqliteMemberDirectory(kit.Db.ConnectionString), new NoTerminal());
        var grok = await rpc.DispatchAsync("agents.models", new JsonObject { ["cli"] = "grok" }, Ct);
        Assert.True(grok!["listed"]!.GetValue<bool>());
        Assert.Equal(["grok-4-fast"], grok["retired"]!.AsArray().Select(m => m!.GetValue<string>()));
        Assert.DoesNotContain("grok-4-fast", grok["models"]!.AsArray().Select(m => m!.GetValue<string>()));
        var claude = await rpc.DispatchAsync("agents.models", new JsonObject { ["cli"] = "claude" }, Ct);
        Assert.False(claude!["listed"]!.GetValue<bool>());
        Assert.Empty(claude["retired"]!.AsArray());
    }

    // ------------------------------------------------------------------ a run

    private static void SetDev2Model(LaunchKit kit, string model)
    {
        var id = new SqliteMemberDirectory(kit.Db.ConnectionString).Find("alpha", "dev2")!.Id;
        new BusStore(kit.Db.ConnectionString).UpdateMember(id, "grok", "", model, "default");
    }

    private static async Task<RunRecordStore.Record> RunDev2Async(LaunchKit kit)
    {
        var before = kit.Records.All().Count(r => r.Member == "dev2");
        kit.Backend.Script = (_, p) => { p.Exit(0); return Task.CompletedTask; };
        await kit.Bus.PersonTellAsync("alpha", "dev2", "do the work", ct: Ct);
        await Wait.UntilAsync(() => kit.Records.All().Count(r => r.Member == "dev2" && r.EndClass is not null) > before, "dev2's run");
        return kit.Records.All().Last(r => r.Member == "dev2");
    }

    private static string? Status(Message m) => JsonNode.Parse(m.Payload)?["status"]?.GetValue<string>();

    private static string[] Argv(RunRecordStore.Record r) => JsonNode.Parse(r.Argv!)!.AsArray().Select(a => a!.GetValue<string>()).ToArray();

    [Fact]
    public async Task A_run_with_a_stale_member_model_runs_the_agents_default_and_says_so_in_the_log_and_on_the_thread()
    {
        var log = new ConcurrentQueue<string>();
        await using var kit = await LaunchKit.StartAsync(log: log.Enqueue);
        kit.Launcher.OfferedModels = new ModelCatalog(new FakeListing("grok-4.7", "grok-4.6")).OfferedAsync;
        kit.Defaults.Set(AgentCli.Grok, "grok-4.7");
        SetDev2Model(kit, "grok-4-fast");

        var r = await RunDev2Async(kit);
        Assert.Equal(("grok-4.7", ModelSources.Agent), (r.Model, r.ModelSource));
        Assert.Contains("grok-4.7", Argv(r));
        Assert.DoesNotContain(Argv(r), a => a.Contains("grok-4-fast"));
        var note = "The model grok-4-fast is no longer offered by Grok; this run uses the agent's default (grok-4.7).";
        Assert.Contains(log, l => l.EndsWith(": " + note, StringComparison.Ordinal));
        Assert.Contains(kit.Messages(), m => m.Source == "alpha/dev2" && m.Type == MessageTypes.Progress && Status(m) == note);
    }

    [Fact]
    public async Task A_run_with_a_name_the_cli_no_longer_lists_and_no_default_runs_the_clis_default()
    {
        await using var kit = await LaunchKit.StartAsync();
        kit.Launcher.OfferedModels = new ModelCatalog(new FakeListing("grok-4.7")).OfferedAsync;
        SetDev2Model(kit, "grok-4.9-gone");

        var r = await RunDev2Async(kit);
        Assert.Equal(("", ModelSources.Cli), (r.Model, r.ModelSource));
        Assert.DoesNotContain(Argv(r), a => a.Contains("grok-4.9-gone"));
        Assert.Contains(kit.Messages(), m => m.Type == MessageTypes.Progress
            && Status(m) == "The model grok-4.9-gone is no longer offered by Grok; this run uses the CLI's default.");
    }

    [Fact]
    public async Task A_run_with_a_known_name_keeps_it_and_says_nothing()
    {
        await using var kit = await LaunchKit.StartAsync();
        kit.Launcher.OfferedModels = new ModelCatalog(new FakeListing("grok-4.7", "grok-4.6")).OfferedAsync;
        kit.Defaults.Set(AgentCli.Grok, "grok-4.7");
        SetDev2Model(kit, "grok-4.6");

        var r = await RunDev2Async(kit);
        Assert.Equal(("grok-4.6", ModelSources.Member), (r.Model, r.ModelSource));
        Assert.Contains("grok-4.6", Argv(r));
        Assert.DoesNotContain(kit.Messages(), m => m.Type == MessageTypes.Progress && (Status(m) ?? "").Contains("no longer offered"));
    }
}
