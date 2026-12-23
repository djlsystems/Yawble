using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Agents;
using Yawble.Core.Bus;
using Yawble.Core.Concierge;
using Yawble.Core.Gateway;
using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Launch;
using Yawble.Core.Tests.Policy;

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
        Assert.Equal("The model grok-4-fast is no longer offered by Grok Build (xAI); this run uses the agent's default (grok-4.7).",
            AgentModels.ReplacedNote(r, AgentCli.Grok));
    }

    [Fact]
    public void An_unknown_agent_default_falls_back_to_the_settings_model_then_the_clis_own()
    {
        var settings = new FakeSettings("grok-4.6");
        var viaSettings = AgentModels.Resolve(null, "grok-4-fast", () => settings.DefaultModel(AgentCli.Grok), Offers("grok-4.6"));
        Assert.Equal(new ModelResolution("grok-4.6", ModelSources.Settings, "grok-4-fast"), viaSettings);
        Assert.Equal("The model grok-4-fast is no longer offered by Grok Build (xAI); this run uses the model your Grok Build (xAI) settings name (grok-4.6).",
            AgentModels.ReplacedNote(viaSettings, AgentCli.Grok));

        // Member, agent and settings all stale: the CLI's own default; the member's name is the one reported.
        var viaCli = AgentModels.Resolve("grok-3", "grok-4-fast", () => "grok-2", Offers("grok-4.7"));
        Assert.Equal(new ModelResolution("", ModelSources.Cli, "grok-3"), viaCli);
        Assert.Equal("The model grok-3 is no longer offered by Grok Build (xAI); this run uses the CLI's default.", AgentModels.ReplacedNote(viaCli, AgentCli.Grok));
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
        var note = "The model grok-4-fast is no longer offered by Grok Build (xAI); this run uses the agent's default (grok-4.7).";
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
            && Status(m) == "The model grok-4.9-gone is no longer offered by Grok Build (xAI); this run uses the CLI's default.");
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

    // ------------------------------------------------------------------ Grok (unified)

    [Fact]
    public async Task Grok_unified_drops_the_same_retired_names_as_grok_and_keeps_its_own()
    {
        Assert.Equal(ModelCatalog.Retired(AgentCli.Grok), ModelCatalog.Retired(AgentCli.GrokUnified));
        Assert.Contains("grok-4-fast", ModelCatalog.Retired(AgentCli.GrokUnified));
        foreach (var model in ModelCatalog.GrokUnifiedModels)
            Assert.DoesNotContain(model, ModelCatalog.Retired(AgentCli.GrokUnified));

        // No listing: only the retired name is refused; a custom or built-in name stands.
        var offered = await new ModelCatalog().OfferedAsync(AgentCli.GrokUnified, Ct);
        Assert.False(offered("grok-4-fast"));
        Assert.True(offered("grok-4.7"));
        Assert.True(offered("grok-custom"));

        // A settings name that is retired is never in the list.
        var list = await new ModelCatalog(settings: new FakeSettings("grok-4-fast")).ListAsync(AgentCli.GrokUnified, false, Ct);
        Assert.DoesNotContain("grok-4-fast", list.Models);
        Assert.Equal(ModelCatalog.GrokUnifiedModels, list.Models);

        var r = AgentModels.Resolve("grok-4-fast", "grok-4.6", () => null, offered);
        Assert.Equal(new ModelResolution("grok-4.6", ModelSources.Agent, "grok-4-fast"), r);
        Assert.Equal("The model grok-4-fast is no longer offered by Grok (unified); this run uses the agent's default (grok-4.6).",
            AgentModels.ReplacedNote(r, AgentCli.GrokUnified));
    }

    [Fact]
    public async Task Agents_models_names_the_retired_names_for_grok_unified()
    {
        await using var kit = await LaunchKit.StartAsync();
        var rpc = new AgentInfoRpc(kit.Launcher, kit.Defaults, new ModelCatalog(), kit.Clis, kit.Records,
            new SqliteMemberDirectory(kit.Db.ConnectionString), new NoTerminal());
        var unified = await rpc.DispatchAsync("agents.models", new JsonObject { ["cli"] = "grok-unified" }, Ct);
        Assert.Equal(["grok-4-fast"], unified!["retired"]!.AsArray().Select(m => m!.GetValue<string>()));
        Assert.DoesNotContain("grok-4-fast", unified["models"]!.AsArray().Select(m => m!.GetValue<string>()));
    }

    [Fact]
    public async Task A_grok_unified_run_with_a_retired_member_model_runs_the_agents_default_and_says_so()
    {
        var root = Path.Combine(TestTemp.Root, "yawble-stale-grok2-" + Guid.NewGuid().ToString("N")[..8]);
        var home = Path.Combine(root, "machine", "home");
        Directory.CreateDirectory(home);
        var bin = Path.Combine(root, "host-clis", "grok");
        Directory.CreateDirectory(bin);
        var exe = Path.Combine(bin, OperatingSystem.IsWindows() ? "grok.exe" : "grok");
        File.WriteAllText(exe, "");
        string[] config = [Path.Combine(home, ".grok")];
        var auth = Path.Combine(home, ".grok", "auth.json");
        var signedIn = new CliSignIn(SignInStatus.SignedIn, "signed in", [new CliSignInFile(auth, SignInAccess.ReadOnly, true, "Grok")],
            new Dictionary<string, string> { [SignInCatalog.GrokAuthVariable] = auth });
        var clis = new FakeCliDetector(
            TestClis.Found("claude", exe, [bin], []),
            TestClis.Found("grok-unified", exe, [bin], config, version: "2.0.9") with { Variant = GrokDetector.Unified, SignIn = signedIn });
        try
        {
            var log = new ConcurrentQueue<string>();
            await using var kit = await LaunchKit.StartAsync(clis: clis, credentials: new HostSignInModes(), log: log.Enqueue);
            kit.Launcher.OfferedModels = new ModelCatalog().OfferedAsync;
            kit.Backend.Script = (_, p) => { p.Exit(0); return Task.CompletedTask; };
            kit.Defaults.Set(AgentCli.GrokUnified, "grok-4.6");
            await kit.Bus.AddMemberAsync("alpha", "dev3", "grok-unified", ct: Ct);
            var id = new SqliteMemberDirectory(kit.Db.ConnectionString).Find("alpha", "dev3")!.Id;
            new BusStore(kit.Db.ConnectionString).UpdateMember(id, "grok-unified", "", "grok-4-fast", "default");

            await kit.Bus.PersonTellAsync("alpha", "dev3", "hello", ct: Ct);
            await Wait.UntilAsync(() => kit.Backend.Requests.Any(r => LaunchKit.IsFor(r.Json, "dev3")), "dev3's run");
            var json = kit.Backend.Requests.First(r => LaunchKit.IsFor(r.Json, "dev3")).Json;
            var request = JsonNode.Parse(json)!.AsObject();
            Assert.Equal("grok-4.6", LaunchKit.Env(request)["GROK_DEFAULT_MODEL"]);
            Assert.Contains("--model grok-4.6", request["process"]!["commandLine"]!.GetValue<string>());
            Assert.DoesNotContain("grok-4-fast", json);
            var note = "The model grok-4-fast is no longer offered by Grok (unified); this run uses the agent's default (grok-4.6).";
            Assert.Contains(log, l => l.EndsWith(": " + note, StringComparison.Ordinal));
            await Wait.UntilAsync(() => kit.Messages().Any(m => m.Source == "alpha/dev3" && m.Type == MessageTypes.Progress && Status(m) == note), "the note");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    // ------------------------------------------------------------------ a retired name in another letter case or padded

    public static TheoryData<string, string> RetiredSpellings()
    {
        var data = new TheoryData<string, string>();
        foreach (var cli in new[] { "grok", "grok-unified" })
            foreach (var name in new[] { "GROK-4-FAST", "Grok-4-Fast", " GROK-4-FAST " })
                data.Add(cli, name);
        return data;
    }

    [Theory]
    [MemberData(nameof(RetiredSpellings))]
    public async Task A_retired_name_in_any_letter_case_or_padded_is_never_offered_nor_listed(string cliId, string name)
    {
        var cli = cliId == "grok" ? AgentCli.Grok : AgentCli.GrokUnified;
        Assert.True(ModelCatalog.IsRetired(cli, name));
        Assert.False(ModelCatalog.IsRetired(AgentCli.Claude, name));

        var offered = await new ModelCatalog().OfferedAsync(cli, Ct);
        Assert.False(offered(name));
        Assert.False(offered(name.Trim()));
        Assert.True(offered("grok-custom"));

        // A settings name or a run's name spelled so never reaches the list.
        var list = await new ModelCatalog(settings: new FakeSettings(name)).ListAsync(cli, true, Ct);
        Assert.DoesNotContain(list.Models, m => m.Contains("grok-4-fast", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(ModelCatalog.Known(cli), list.Models);
    }

    /// <summary>A grok-unified member dev3 on a fake grok 2.x; legacy Grok uses the kit's own dev2.</summary>
    private static async Task<(LaunchKit Kit, string Member, string Root)> StartRetiredKitAsync(AgentCli cli, ConcurrentQueue<string> log)
    {
        var root = Path.Combine(TestTemp.Root, "yawble-stale-case-" + Guid.NewGuid().ToString("N")[..8]);
        if (cli == AgentCli.Grok)
        {
            var grokKit = await LaunchKit.StartAsync(log: log.Enqueue);
            return (grokKit, "dev2", root);
        }
        var home = Path.Combine(root, "machine", "home");
        Directory.CreateDirectory(home);
        var bin = Path.Combine(root, "host-clis", "grok");
        Directory.CreateDirectory(bin);
        var exe = Path.Combine(bin, OperatingSystem.IsWindows() ? "grok.exe" : "grok");
        File.WriteAllText(exe, "");
        string[] config = [Path.Combine(home, ".grok")];
        var auth = Path.Combine(home, ".grok", "auth.json");
        var signedIn = new CliSignIn(SignInStatus.SignedIn, "signed in", [new CliSignInFile(auth, SignInAccess.ReadOnly, true, "Grok")],
            new Dictionary<string, string> { [SignInCatalog.GrokAuthVariable] = auth });
        var clis = new FakeCliDetector(
            TestClis.Found("claude", exe, [bin], []),
            TestClis.Found("grok-unified", exe, [bin], config, version: "2.0.9") with { Variant = GrokDetector.Unified, SignIn = signedIn });
        var kit = await LaunchKit.StartAsync(clis: clis, credentials: new HostSignInModes(), log: log.Enqueue);
        await kit.Bus.AddMemberAsync("alpha", "dev3", "grok-unified", ct: Ct);
        return (kit, "dev3", root);
    }

    private static async Task<JsonObject> RunRetiredAsync(LaunchKit kit, AgentCli cli, string member, string memberModel, string? agentDefault)
    {
        kit.Launcher.OfferedModels = new ModelCatalog().OfferedAsync;
        kit.Backend.Script = (_, p) => { p.Exit(0); return Task.CompletedTask; };
        if (agentDefault is not null) kit.Defaults.Set(cli, agentDefault);
        var id = new SqliteMemberDirectory(kit.Db.ConnectionString).Find("alpha", member)!.Id;
        new BusStore(kit.Db.ConnectionString).UpdateMember(id, cli.Id(), "", memberModel, "default");
        await kit.Bus.PersonTellAsync("alpha", member, "hello", ct: Ct);
        await Wait.UntilAsync(() => kit.Backend.Requests.Any(r => LaunchKit.IsFor(r.Json, member)), member + "'s run");
        return JsonNode.Parse(kit.Backend.Requests.First(r => LaunchKit.IsFor(r.Json, member)).Json)!.AsObject();
    }

    /// <summary>No spelling of the retired name in the launch request (argv, command line, env, seeds) nor any file under the run's home.</summary>
    private static void AssertNoRetiredName(JsonObject request)
    {
        Assert.DoesNotContain("grok-4-fast", request.ToJsonString(), StringComparison.OrdinalIgnoreCase);
        var env = LaunchKit.Env(request);
        Assert.DoesNotContain(env, kv => kv.Value.Contains("grok-4-fast", StringComparison.OrdinalIgnoreCase));
        foreach (var dir in new[] { "GROK_HOME", "HOME" })
        {
            if (!env.TryGetValue(dir, out var path) || !Directory.Exists(path)) continue;
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                Assert.DoesNotContain("grok-4-fast", File.ReadAllText(file), StringComparison.OrdinalIgnoreCase);
        }
    }

    private static string NoteName(AgentCli cli) => cli == AgentCli.Grok ? "Grok Build (xAI)" : "Grok (unified)";

    [Theory]
    [MemberData(nameof(RetiredSpellings))]
    public async Task A_run_with_a_retired_member_model_in_any_letter_case_runs_the_agents_default_with_one_note(string cliId, string name)
    {
        var cli = cliId == "grok" ? AgentCli.Grok : AgentCli.GrokUnified;
        var log = new ConcurrentQueue<string>();
        var (kit, member, root) = await StartRetiredKitAsync(cli, log);
        try
        {
            await using (kit)
            {
                var request = await RunRetiredAsync(kit, cli, member, name, "grok-4.6");
                if (cli == AgentCli.GrokUnified)
                {
                    Assert.Equal("grok-4.6", LaunchKit.Env(request)["GROK_DEFAULT_MODEL"]);
                    var toml = Path.Combine(LaunchKit.Env(request)["GROK_HOME"], "config.toml");
                    Assert.True(File.Exists(toml), "the run's config.toml is written");
                    Assert.DoesNotContain("grok-4-fast", File.ReadAllText(toml), StringComparison.OrdinalIgnoreCase);
                }
                Assert.Contains("--model grok-4.6", request["process"]!["commandLine"]!.GetValue<string>());
                AssertNoRetiredName(request);

                var note = $"The model {name.Trim()} is no longer offered by {NoteName(cli)}; this run uses the agent's default (grok-4.6).";
                await Wait.UntilAsync(() => kit.Messages().Any(m => m.Source == "alpha/" + member && m.Type == MessageTypes.Progress && Status(m) == note), "the note");
                Assert.Single(log, l => l.EndsWith(": " + note, StringComparison.Ordinal));
                Assert.Single(kit.Messages(), m => m.Source == "alpha/" + member && m.Type == MessageTypes.Progress && (Status(m) ?? "").Contains("no longer offered"));
            }
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [Theory]
    [InlineData("grok")]
    [InlineData("grok-unified")]
    public async Task A_retired_name_in_upper_case_as_member_model_and_agent_default_runs_the_clis_default(string cliId)
    {
        var cli = cliId == "grok" ? AgentCli.Grok : AgentCli.GrokUnified;
        var log = new ConcurrentQueue<string>();
        var (kit, member, root) = await StartRetiredKitAsync(cli, log);
        try
        {
            await using (kit)
            {
                var request = await RunRetiredAsync(kit, cli, member, "GROK-4-FAST", "GROK-4-FAST");
                AssertNoRetiredName(request);
                if (cli == AgentCli.GrokUnified)
                    Assert.NotEqual("GROK-4-FAST", LaunchKit.Env(request).GetValueOrDefault("GROK_DEFAULT_MODEL"), StringComparer.OrdinalIgnoreCase);
                var note = $"The model GROK-4-FAST is no longer offered by {NoteName(cli)}; this run uses the CLI's default.";
                await Wait.UntilAsync(() => kit.Messages().Any(m => m.Source == "alpha/" + member && m.Type == MessageTypes.Progress && Status(m) == note), "the note");
                Assert.Single(log, l => l.EndsWith(": " + note, StringComparison.Ordinal));
                await Wait.UntilAsync(() => kit.Records.All().Any(r => r.Member == member && r.EndClass is not null), member + "'s record");
                var r = kit.Records.All().Last(r => r.Member == member);
                // Grok (unified) always passes a model: the record names the one it was given.
                Assert.Equal((cli == AgentCli.GrokUnified ? "grok-4.7" : "", ModelSources.Cli), (r.Model, r.ModelSource));
            }
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
