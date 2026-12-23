using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Agents;
using Yawble.Core.Credentials;
using Yawble.Core.Gateway;
using Yawble.Core.Ipc;
using Yawble.Core.Launch;
using Yawble.Core.Link;
using Yawble.Core.Policy;
using Yawble.Core.Provenance;
using Yawble.Core.Sandboxing;
using Yawble.Core.Tests.Agents.YawbleAgent;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Gateway;
using Yawble.Core.Tests.Launch;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Agents;

/// <summary>
/// An agent's Terminal / Test session: its bus server (the CLI's yawble-bridge) is answered as an MCP server with no tools
/// (it was 404: the session has no bus run), through the real gateway and the bridge's relay; and the model the person
/// picks for the session reaches the run (Yawble Agent's YAWBLE_AGENT_MODEL, the command line), the default unchanged
/// when none is picked. Fake sandbox, stand-in CLIs, in-memory network; no real agent CLI.
/// </summary>
public sealed class AgentTestSessionModelAndBusTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonObject Rpc(int? id, string method, JsonObject? p = null)
    {
        var o = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
        if (id is { } i) o["id"] = i;
        if (p is not null) o["params"] = p;
        return o;
    }

    private static async Task<BusReply> Send(JsonNode message) =>
        await NoToolsBus.Instance.HandleAsync(Encoding.UTF8.GetBytes(message.ToJsonString()), CancellationToken.None);

    [Fact]
    public async Task TheSessionsBus_AnswersInitializePingAndAnEmptyToolList_ANotificationIs202_AToolCallSaysThereAreNoTools()
    {
        var init = await Send(Rpc(1, "initialize", new JsonObject { ["protocolVersion"] = "2025-06-18" }));
        Assert.Equal(200, init.Status);
        var result = JsonNode.Parse(init.Json!)!["result"]!;
        Assert.Equal("2025-06-18", result["protocolVersion"]!.GetValue<string>());
        Assert.Equal("yawble-bus", result["serverInfo"]!["name"]!.GetValue<string>());

        // A version it does not speak: its own newest, as the bus server does.
        var odd = JsonNode.Parse((await Send(Rpc(2, "initialize", new JsonObject { ["protocolVersion"] = "1999-01-01" }))).Json!)!;
        Assert.Equal(McpBusServer.SupportedProtocolVersions[0], odd["result"]!["protocolVersion"]!.GetValue<string>());

        var initialized = await Send(Rpc(null, "notifications/initialized"));
        Assert.Equal(202, initialized.Status);
        Assert.Null(initialized.Json);

        Assert.Empty(JsonNode.Parse((await Send(Rpc(3, "tools/list"))).Json!)!["result"]!["tools"]!.AsArray());
        Assert.NotNull(JsonNode.Parse((await Send(Rpc(4, "ping"))).Json!)!["result"]);

        var call = JsonNode.Parse((await Send(Rpc(5, "tools/call", new JsonObject { ["name"] = "progress" }))).Json!)!;
        Assert.Equal(5, call["id"]!.GetValue<int>());
        Assert.Equal(NoToolsBus.NoTools, call["error"]!["message"]!.GetValue<string>());
        var other = JsonNode.Parse((await Send(Rpc(6, "resources/list"))).Json!)!;
        Assert.Equal(-32601, other["error"]!["code"]!.GetValue<int>());

        var batch = await Send(new JsonArray(Rpc(7, "ping"), Rpc(null, "notifications/cancelled")));
        Assert.Equal(200, batch.Status);
        Assert.Single(JsonNode.Parse(batch.Json!)!.AsArray());
        Assert.Equal(400, (await NoToolsBus.Instance.HandleAsync("not json"u8.ToArray(), CancellationToken.None)).Status);
    }

    [Fact]
    public async Task ATerminalSessionsBridge_InitializesThroughTheRealGateway_AndListsNoTools()
    {
        await using var f = await GatewayFixture.StartAsync();
        f.Credentials.Set(CredentialSlot.ClaudeSetupToken, FakeSecrets.SetupToken);
        await using var kit = await LaunchKit.StartAsync(wallSec: 3600, credentials: new ServiceCredentialModes(f.Credentials, f.GrokHome),
            db: f.Db, gateways: new GatewayRunFactory(f.Host));
        var hub = new TerminalHub(new AppEvents());
        using var terminals = new RunTerminalBridge(kit.Registry, hub, (_, _) => null, AgentTestSessions.ChannelFor);
        JsonObject? init = null;
        JsonArray? tools = null;
        List<string>? relayLog = null;
        string? failed = null;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        kit.Backend.Script = async (req, _) =>
        {
            try
            {
                // The CLI's MCP client on the session's bus server: yawble-bridge's relay with what the sandbox gives it.
                var env = LaunchKit.Env(req);
                var proxy = new Uri(req["runtimeConfig"]!["networkProxy"]!.GetValue<string>());
                await using var bridge = BridgeProcess.Start(proxy, env[AgentPresets.RunTokenVariable]);
                init = await bridge.InitializeAsync();
                tools = (await bridge.RequestAsync("tools/list"))["result"]?["tools"]?.AsArray();
                lock (bridge.Stderr) relayLog = [.. bridge.Stderr];
            }
            catch (Exception ex) { failed = ex.ToString(); }
            finally { done.TrySetResult(); }
        }; // then runs until stopped
        var tests = new AgentTestSessions(kit.Launcher, null, hub, kit.Clis);

        await tests.StartAsync("claude", diagnostic: false, Ct);
        await done.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);

        Assert.Null(failed);
        Assert.True(init!["result"] is not null, init.ToJsonString()); // was: "bus refused the call: HTTP 404"
        Assert.Equal("yawble-bus", init["result"]!["serverInfo"]!["name"]!.GetValue<string>());
        Assert.NotNull(tools);
        Assert.Empty(tools);
        Assert.DoesNotContain(relayLog!, l => l.Contains("404"));
        Assert.True(await tests.StopAsync("claude"));
    }

    // ------------------------------------------------------------------ the session's model (Yawble Agent)

    private const string CloudToken = "yat_FAKE-agent-token-for-tests-0000";

    private sealed class Modes(YawbleAgentModel model) : ICredentialModes
    {
        private readonly HostSignInModes _host = new(model);

        public CredentialMode? ModeFor(AgentCli cli) => cli switch
        {
            AgentCli.Claude => CredentialMode.ClaudeSubscription,
            AgentCli.Grok => CredentialMode.GrokGatewaySignIn,
            _ => AgentPresets.HostSignInMode(cli),
        };

        public string? NotReady(AgentCli cli) => _host.NotReady(cli);
    }

    private static async Task<LaunchKit> YawbleAgentKitAsync(TempDb creds)
    {
        var store = CredentialService.FileFallback(Path.Combine(creds.Dir, "creds"), creds.ConnectionString);
        var link = YawbleCloudLink.From("https://cloud.example.com/", "inst-42", null)!;
        var model = new YawbleAgentModel(store) { CloudLink = () => link };
        YawbleAgentModelTests.GiveAccess(model, link, CloudToken);
        var kit = await LaunchKit.StartAsync(wallSec: 3600, credentials: new Modes(model));
        ((FakeCliDetector)kit.Clis).Replace(TestClis.StandIn(kit.Root, kit.Host.Home, AgentClis.YawbleAgent));
        return kit;
    }

    /// <summary>Starts a Yawble Agent session (over agents.test, as the window asks) and answers its run's environment and the start's answer.</summary>
    private static async Task<(Dictionary<string, string> Env, JsonObject Started)> StartYawbleAgentAsync(JsonObject p)
    {
        using var creds = new TempDb();
        await using var kit = await YawbleAgentKitAsync(creds);
        var hub = new TerminalHub(new AppEvents());
        using var terminals = new RunTerminalBridge(kit.Registry, hub, (_, _) => null, AgentTestSessions.ChannelFor);
        kit.Backend.Script = (_, _) => Task.CompletedTask; // runs until stopped
        var tests = new AgentTestSessions(kit.Launcher, null, hub, kit.Clis);
        var dispatcher = new RpcDispatcher(new SandboxPlatformInfo(), () => [], agentTests: tests);

        var started = (await dispatcher.DispatchAsAsync(Actor.Window, "agents.test", p, Ct))!.AsObject();
        await Wait.UntilAsync(() => kit.Backend.Requests.Count == 1, "launched");
        var env = LaunchKit.Env(JsonNode.Parse(kit.Backend.Requests[0].Json)!.AsObject());
        // The session's gateway answers its bus (no tools), not the 404 of a run without one.
        FakeGatewayFactory.FakeGateway gateway;
        lock (kit.Gateways.Started) gateway = kit.Gateways.Started.Single();
        Assert.Same(NoToolsBus.Instance, gateway.Run.Tools);
        await Wait.UntilAsync(() => hub.SessionOf(AgentTestSessions.Channel(AgentClis.YawbleAgent)) is { Ended: false }, "session live");
        Assert.True(await tests.StopAsync(AgentClis.YawbleAgent));
        return (env, started);
    }

    [Fact]
    public async Task APickedModel_ReachesTheSessionsEnvironmentAndCommandLine()
    {
        var (env, started) = await StartYawbleAgentAsync(new JsonObject { ["cli"] = AgentClis.YawbleAgent, ["model"] = " claude-sonnet-4-6 ", ["diagnostic"] = false });

        Assert.Equal("claude-sonnet-4-6", env[AgentPresets.YawbleAgentModelVariable]);
        Assert.Equal("claude-sonnet-4-6", started["model"]!.GetValue<string>());
        Assert.Contains("claude-sonnet-4-6", started["commandLine"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task NoModelPicked_TheSessionRunsTheDefaultAsBefore(string? model)
    {
        var p = new JsonObject { ["cli"] = AgentClis.YawbleAgent, ["diagnostic"] = false };
        if (model is not null) p["model"] = model;
        var (env, started) = await StartYawbleAgentAsync(p);

        Assert.Equal(ModelCatalog.YawbleAgentModels[0], env[AgentPresets.YawbleAgentModelVariable]);
        Assert.Null(started["model"]);
    }

    [Fact]
    public async Task ABadModel_IsBadParams_BeforeAnythingIsDetectedOrStarted()
    {
        var detector = new FakeCliDetector(new DetectedCli("claude", true, "/usr/bin/claude", "/opt/claude/claude", "1.2.3", "other",
            ["/opt/claude"], ["/home/u/.claude"], [], "install it"));
        var hub = new TerminalHub(new AppEvents());
        var tests = new AgentTestSessions(null, "no launcher", hub, detector);
        var dispatcher = new RpcDispatcher(new SandboxPlatformInfo(), () => [], agentTests: tests);

        foreach (JsonNode bad in new JsonNode[] { "two words", "x;rm", new string('a', 129), 7, new JsonArray() })
        {
            var refused = await Assert.ThrowsAsync<RpcException>(() => dispatcher.DispatchAsAsync(Actor.Window, "agents.test",
                new JsonObject { ["cli"] = "claude", ["model"] = bad.DeepClone(), ["diagnostic"] = false }, Ct));
            Assert.Equal("bad_params", refused.Code);
        }
        Assert.False(hub.IsLive(AgentTestSessions.Channel("claude")));
        // A good one gets past the model check (here refused for the missing launcher).
        var noLauncher = await Assert.ThrowsAsync<RpcException>(() => tests.StartAsync("claude", null, "opus", false, Ct));
        Assert.Equal("unavailable", noLauncher.Code);
    }
}
