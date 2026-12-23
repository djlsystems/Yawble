using System.Text.Json.Nodes;
using Yawble.Core.Agents;
using Yawble.Core.Bus;
using Yawble.Core.Credentials;
using Yawble.Core.Launch;
using Yawble.Core.Link;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Launch;
using Xunit;

namespace Yawble.Core.Tests.Agents.YawbleAgent;

/// <summary>
/// A Yawble Agent member's run through the launcher (fake sandbox, fake gateway, a stand-in yawble-agent): refused before
/// anything starts, with the one sentence saying what to do, while this computer is not linked to Yawble Cloud or not
/// signed in there; otherwise launched with the gateway's model host and the run token as its key, the bus in its MCP
/// file, its own home with no Yawble Cloud sign-in in it (one left there is removed before the run), and the agent token
/// nowhere in the request, the seeds or the run record.
/// </summary>
public sealed class YawbleAgentModelLaunchTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Member = "ya";

    /// <summary>Claude and Grok on the app's own test modes; Yawble Agent on its own, asking its model source as the app does.</summary>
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

    /// <summary>The model source over its own credential store (a 0600 file in <paramref name="creds"/>'s folder); not linked.</summary>
    private static YawbleAgentModel ModelIn(TempDb creds) =>
        new(CredentialService.FileFallback(Path.Combine(creds.Dir, "creds"), creds.ConnectionString));

    /// <summary>Linked to https://cloud.example.com/, and the link gave yawble-agent <see cref="CloudToken"/> (in memory only).</summary>
    private static YawbleAgentModel SignedInModelIn(TempDb creds)
    {
        var store = CredentialService.FileFallback(Path.Combine(creds.Dir, "creds"), creds.ConnectionString);
        var link = YawbleCloudLink.From("https://cloud.example.com/", "inst-42", null)!;
        var model = new YawbleAgentModel(store) { CloudLink = () => link };
        YawbleAgentModelTests.GiveAccess(model, link, CloudToken);
        return model;
    }

    private static async Task<LaunchKit> KitAsync(YawbleAgentModel model)
    {
        var kit = await LaunchKit.StartAsync(credentials: new Modes(model));
        ((FakeCliDetector)kit.Clis).Replace(TestClis.StandIn(kit.Root, kit.Host.Home, AgentClis.YawbleAgent));
        await kit.Bus.AddMemberAsync("alpha", Member, AgentClis.YawbleAgent, Ct);
        return kit;
    }

    [Fact]
    public async Task NotLinkedToYawbleCloud_TheRunIsRefusedBeforeLaunch_WithTheSentence()
    {
        using var creds = new TempDb();
        await using var kit = await KitAsync(ModelIn(creds));
        kit.Backend.Script = (_, p) => { p.Exit(0); return Task.CompletedTask; };
        await kit.Bus.PersonTellAsync("alpha", Member, "build it", ct: Ct);
        var outcome = await kit.OutcomeAsync(Member);

        Assert.Equal(MessageTypes.Failed, outcome.Type);
        Assert.Equal(FailureClasses.StartFailed, Payload.Field(outcome, "failureClass"));
        Assert.Equal("Connect this computer to Yawble Cloud to use yawble-agent.", Payload.Field(outcome, "reason"));
        // Stopped before the run: no gateway, no sandbox for it.
        await kit.OutcomeAsync("Manager");
        lock (kit.Gateways.Started) Assert.DoesNotContain(kit.Gateways.Started, g => g.Run.Member == Member);
        lock (kit.Backend.Requests) Assert.DoesNotContain(kit.Backend.Requests, r => LaunchKit.IsFor(r.Json, Member));
    }

    [Fact]
    public async Task SignedIn_TheRunGetsTheGatewayHostAndThePlaceholder_AndNoCloudSignInInItsHome()
    {
        using var creds = new TempDb();
        var model = SignedInModelIn(creds);
        await using var kit = await KitAsync(model);

        // An earlier run's agent signed in to Yawble Cloud inside its home: the file must be gone before this run starts.
        var layout = kit.Layout(Member, AgentCli.YawbleAgent);
        var cloudToken = AgentPresets.YawbleAgentCloudTokenFile(layout);
        Directory.CreateDirectory(Path.GetDirectoryName(cloudToken)!);
        File.WriteAllText(cloudToken, """{"token":"FAKE-cloud-token","site":"https://cloud.yawble.ai"}""");
        File.SetAttributes(cloudToken, FileAttributes.ReadOnly);

        bool? cloudTokenDuringRun = null;
        JsonObject? request = null;
        kit.Backend.Script = (req, p) =>
        {
            request = req;
            cloudTokenDuringRun = File.Exists(cloudToken);
            p.Exit(0);
            return Task.CompletedTask;
        };
        await kit.Bus.PersonTellAsync("alpha", Member, "build it", ct: Ct);
        var outcome = await kit.OutcomeAsync(Member);
        Assert.NotEqual(FailureClasses.StartFailed, Payload.Field(outcome, "failureClass"));

        Assert.False(cloudTokenDuringRun);
        Assert.False(File.Exists(cloudToken));
        var env = LaunchKit.Env(request!);
        FakeGatewayFactory.FakeGateway gateway;
        lock (kit.Gateways.Started) gateway = kit.Gateways.Started.Last(g => g.Run.Member == Member);
        Assert.Equal(CredentialMode.YawbleAgentGatewayModel, gateway.Run.Credential);
        Assert.Equal("http://yawble-agent.yawble.internal", env["YAWBLE_AGENT_GATEWAY_URL"]);
        Assert.Equal(gateway.RunToken, env["YAWBLE_AGENT_GATEWAY_TOKEN"]);
        Assert.Equal(ModelCatalog.YawbleAgentModels[0], env["YAWBLE_AGENT_MODEL"]);
        Assert.Equal(AgentPresets.YawbleAgentHome(layout), env["YAWBLE_AGENT_HOME"]);
        Assert.DoesNotContain("YAWBLE_AGENT_CLOUD_SITE", env.Keys);
        Assert.DoesNotContain("YAWBLE_AGENT_BRAVE_API_KEY", env.Keys);
        foreach (var retired in new[] { "YAWBLE_AGENT_BASE_URL", "YAWBLE_AGENT_API_KEY", "YAWBLE_AGENT_AUTH_MODE" })
            Assert.DoesNotContain(retired, env.Keys);
        // The gateway plan serves the bus and the agent's model host, nothing else.
        Assert.Equal([AgentPresets.BusHost, AgentPresets.YawbleAgentModelHost], gateway.Plan!.Vhosts.Select(v => v.Host));
        // The bus is in its MCP file (so its tools load), and no seed is a sign-in.
        var mcp = JsonNode.Parse(File.ReadAllText(AgentPresets.McpConfigPath(layout)))!["mcpServers"]!.AsObject();
        Assert.Equal(["bus"], mcp.Select(p => p.Key));
        Assert.False(Directory.Exists(AgentPresets.YawbleAgentHome(layout))
                     && Directory.EnumerateFiles(AgentPresets.YawbleAgentHome(layout), "cloud-token.json", SearchOption.AllDirectories).Any());

        // The agent token is nowhere the run or its record can show it.
        Assert.DoesNotContain(CloudToken, request!.ToJsonString());
        Assert.DoesNotContain(CloudToken, string.Join("\n", kit.Records.All().Select(r => r.ToString())));
        Assert.DoesNotContain(CloudToken, outcome.Payload);
        foreach (var file in Directory.EnumerateFiles(layout.Workspace, "*", SearchOption.AllDirectories))
            Assert.DoesNotContain(CloudToken, File.ReadAllText(file));
    }

    private const string CloudToken = "yat_FAKE-agent-token-for-tests-0000";

    [Fact]
    public async Task WithAComputerPolicy_TheRunGetsItsFileFresh_AndTheInstanceId()
    {
        using var creds = new TempDb();
        await using var kit = await KitAsync(SignedInModelIn(creds));
        var policy = new YawbleAgentPolicyFile("inst_Q1w2E3r4",
            """{"org":{"id":"org_A1","name":"Acme"},"managed":true,"version":8,"settings":{"agent.noYolo":true},"instanceId":"inst_Q1w2E3r4","issued":"2026-12-08T12:00:00.0000000Z","sig":null}""");
        kit.Launcher.YawbleAgentPolicy = () => policy;
        // An earlier run left a file with a key of its own: this run's is written fresh, never merged with it.
        var layout = kit.Layout(Member, AgentCli.YawbleAgent);
        var file = AgentPresets.YawbleAgentPolicyPath(layout);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, """{"settings":{"agent.webTools":true},"extra":1}""");

        string? during = null;
        JsonObject? request = null;
        kit.Backend.Script = (req, p) =>
        {
            request = req;
            during = File.Exists(file) ? File.ReadAllText(file) : null;
            p.Exit(0);
            return Task.CompletedTask;
        };
        await kit.Bus.PersonTellAsync("alpha", Member, "build it", ct: Ct);
        var outcome = await kit.OutcomeAsync(Member);
        Assert.NotEqual(FailureClasses.StartFailed, Payload.Field(outcome, "failureClass"));
        Assert.Equal(policy.Content, during);
        var env = LaunchKit.Env(request!);
        Assert.Equal(file, env["YAWBLE_AGENT_POLICY"]);
        Assert.Equal("inst_Q1w2E3r4", env["YAWBLE_INSTANCE_ID"]);
    }

    [Fact]
    public async Task WithoutAComputerPolicy_TheRunGetsNeitherVariable_AndAnEarlierRunsFileIsRemoved()
    {
        using var creds = new TempDb();
        await using var kit = await KitAsync(SignedInModelIn(creds));
        kit.Launcher.YawbleAgentPolicy = () => null;
        var layout = kit.Layout(Member, AgentCli.YawbleAgent);
        var file = AgentPresets.YawbleAgentPolicyPath(layout);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, """{"settings":{"agent.noYolo":true}}""");

        bool? fileDuringRun = null;
        JsonObject? request = null;
        kit.Backend.Script = (req, p) =>
        {
            request = req;
            fileDuringRun = File.Exists(file);
            p.Exit(0);
            return Task.CompletedTask;
        };
        await kit.Bus.PersonTellAsync("alpha", Member, "build it", ct: Ct);
        var outcome = await kit.OutcomeAsync(Member);
        Assert.NotEqual(FailureClasses.StartFailed, Payload.Field(outcome, "failureClass"));
        Assert.False(fileDuringRun);
        var env = LaunchKit.Env(request!);
        Assert.DoesNotContain("YAWBLE_AGENT_POLICY", env.Keys);
        Assert.DoesNotContain("YAWBLE_INSTANCE_ID", env.Keys);
    }

    private const string Instance = "inst_Q1w2E3r4";

    /// <summary>The computer policy store the app wires into the launcher (CoreServices), on this computer's attachment.</summary>
    private static ComputerPolicyStore PolicyStoreIn(TempDb creds, LaunchKit kit)
    {
        var store = new ComputerPolicyStore(Path.Combine(creds.Dir, "policy"), () => Instance);
        kit.Launcher.YawbleAgentPolicy = store.AgentFile;
        kit.Launcher.YawbleAgentNoYolo = store.NoYolo;
        return store;
    }

    private static AppliedComputerPolicy PolicyVersion(int version, string settings) => new()
    {
        InstanceId = Instance, Org = "org_A1", OrgName = "Acme", Version = version,
        Settings = JsonNode.Parse(settings)!.AsObject(), Issued = "2026-12-08T12:00:00.0000000Z",
        Applied = DateTimeOffset.UtcNow, BundleId = "bnd_" + version,
    };

    private static string NoYoloSentence(int version) =>
        $"Acme's policy for this computer (version {version}) turns off yolo mode (agent.noYolo), so Yawble Agent members cannot run here. Other agents still can.";

    private static List<Message> Ended(LaunchKit kit, string member) =>
        [.. kit.Messages().Where(m => m.Source == "alpha/" + member && m.Type is MessageTypes.Completed or MessageTypes.Failed)];

    [Fact]
    public async Task NoYoloOn_AYawbleAgentRunIsRefusedBeforeAnythingStarts_WithTheSentence_AndAClaudeRunStarts()
    {
        using var creds = new TempDb();
        await using var kit = await KitAsync(SignedInModelIn(creds));
        var store = PolicyStoreIn(creds, kit);
        store.Save(PolicyVersion(3, """{"agent.noYolo":true,"agent.webTools":false}"""));
        var layout = kit.Layout(Member, AgentCli.YawbleAgent);
        kit.Backend.Script = (_, p) => { p.Exit(0); return Task.CompletedTask; };

        await kit.Bus.PersonTellAsync("alpha", Member, "build it", ct: Ct);
        await kit.Bus.PersonTellAsync("alpha", "dev1", "build it", ct: Ct);
        var outcome = await kit.OutcomeAsync(Member);

        Assert.Equal(MessageTypes.Failed, outcome.Type);
        Assert.Equal(FailureClasses.StartFailed, Payload.Field(outcome, "failureClass"));
        Assert.Equal(NoYoloSentence(3), Payload.Field(outcome, "reason"));
        // Nothing of the run: no gateway (no run token), no sandbox request, no seed or policy file written.
        lock (kit.Gateways.Started) Assert.DoesNotContain(kit.Gateways.Started, g => g.Run.Member == Member);
        lock (kit.Backend.Requests) Assert.DoesNotContain(kit.Backend.Requests, r => LaunchKit.IsFor(r.Json, Member));
        Assert.False(File.Exists(AgentPresets.YawbleAgentPolicyPath(layout)));
        Assert.False(File.Exists(AgentPresets.McpConfigPath(layout)));

        // A Claude Code member on the same computer runs as usual.
        var claude = await kit.OutcomeAsync("dev1");
        Assert.NotEqual(FailureClasses.StartFailed, Payload.Field(claude, "failureClass"));
        lock (kit.Backend.Requests) Assert.Contains(kit.Backend.Requests, r => LaunchKit.IsFor(r.Json, "dev1"));
    }

    [Theory]
    [InlineData("""{"agent.noYolo":false}""")]
    [InlineData("""{"agent.noYolo":"true"}""")]
    [InlineData("""{"agent.noYolo":1}""")]
    [InlineData("""{"agent.noYolo":null}""")]
    [InlineData("""{"agent.webTools":false}""")]
    [InlineData("{}")]
    [InlineData(null)]
    public async Task NoYoloNotTheBooleanTrue_AYawbleAgentRunStartsAsUsual(string? settings)
    {
        using var creds = new TempDb();
        await using var kit = await KitAsync(SignedInModelIn(creds));
        var store = PolicyStoreIn(creds, kit);
        if (settings is not null) store.Save(PolicyVersion(2, settings));
        Assert.Null(store.NoYolo());
        kit.Backend.Script = (_, p) => { p.Exit(0); return Task.CompletedTask; };

        await kit.Bus.PersonTellAsync("alpha", Member, "build it", ct: Ct);
        var outcome = await kit.OutcomeAsync(Member);
        Assert.NotEqual(FailureClasses.StartFailed, Payload.Field(outcome, "failureClass"));
        lock (kit.Backend.Requests) Assert.Contains(kit.Backend.Requests, r => LaunchKit.IsFor(r.Json, Member));
    }

    [Fact]
    public async Task NoYoloInVersion1_ThenVersion2WithoutIt_TheNextRunStarts()
    {
        using var creds = new TempDb();
        await using var kit = await KitAsync(SignedInModelIn(creds));
        var store = PolicyStoreIn(creds, kit);
        store.Save(PolicyVersion(1, """{"agent.noYolo":true}"""));
        kit.Backend.Script = (_, p) => { p.Exit(0); return Task.CompletedTask; };

        await kit.Bus.PersonTellAsync("alpha", Member, "build it", ct: Ct);
        var first = await kit.OutcomeAsync(Member);
        Assert.Equal(NoYoloSentence(1), Payload.Field(first, "reason"));

        store.Save(PolicyVersion(2, """{"agent.webTools":false}"""));
        await kit.Bus.PersonTellAsync("alpha", Member, "build it again", ct: Ct);
        await Wait.UntilAsync(() => Ended(kit, Member).Count >= 2, "the second run to end");
        var second = Ended(kit, Member)[1];
        Assert.NotEqual(FailureClasses.StartFailed, Payload.Field(second, "failureClass"));
        lock (kit.Backend.Requests) Assert.Contains(kit.Backend.Requests, r => LaunchKit.IsFor(r.Json, Member));
    }

    [Fact]
    public async Task SignedInToYawbleCloud_TheRunGetsThePlaceholderOnly_AndTheTokenIsInNoFileEnvOrRecord()
    {
        using var creds = new TempDb();
        await using var kit = await KitAsync(SignedInModelIn(creds));
        var layout = kit.Layout(Member, AgentCli.YawbleAgent);

        JsonObject? request = null;
        kit.Backend.Script = (req, p) =>
        {
            request = req;
            p.Exit(0);
            return Task.CompletedTask;
        };
        await kit.Bus.PersonTellAsync("alpha", Member, "build it", ct: Ct);
        var outcome = await kit.OutcomeAsync(Member);
        Assert.NotEqual(FailureClasses.StartFailed, Payload.Field(outcome, "failureClass"));

        FakeGatewayFactory.FakeGateway gateway;
        lock (kit.Gateways.Started) gateway = kit.Gateways.Started.Last(g => g.Run.Member == Member);
        var env = LaunchKit.Env(request!);
        Assert.Equal("http://yawble-agent.yawble.internal", env["YAWBLE_AGENT_GATEWAY_URL"]);
        Assert.Equal(gateway.RunToken, env["YAWBLE_AGENT_GATEWAY_TOKEN"]);
        Assert.DoesNotContain("yat_", request!.ToJsonString());
        Assert.DoesNotContain("yat_", string.Join("\n", kit.Records.All().Select(r => r.ToString())));
        Assert.DoesNotContain("yat_", outcome.Payload);
        foreach (var file in Directory.EnumerateFiles(layout.Workspace, "*", SearchOption.AllDirectories))
            Assert.DoesNotContain("yat_", File.ReadAllText(file));
        foreach (var file in Directory.EnumerateFiles(kit.Root, "*.log", SearchOption.AllDirectories))
        {
            using var read = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Assert.DoesNotContain("yat_", new StreamReader(read).ReadToEnd());
        }
    }

    [Fact]
    public async Task TurnedOffByTheOrganization_TheRunIsRefusedBeforeLaunch_WithTheSentence()
    {
        using var creds = new TempDb();
        var model = SignedInModelIn(creds);
        model.Access.Handle(new System.Text.Json.Nodes.JsonObject { ["type"] = "agent.access.ended", ["reason"] = "agent_off", ["message"] = "yawble-agent is turned off by your organization." });
        await using var kit = await KitAsync(model);
        kit.Backend.Script = (_, p) => { p.Exit(0); return Task.CompletedTask; };
        await kit.Bus.PersonTellAsync("alpha", Member, "build it", ct: Ct);
        var outcome = await kit.OutcomeAsync(Member);
        Assert.Equal(FailureClasses.StartFailed, Payload.Field(outcome, "failureClass"));
        Assert.Equal("yawble-agent is turned off by your organization.", Payload.Field(outcome, "reason"));
        lock (kit.Backend.Requests) Assert.DoesNotContain(kit.Backend.Requests, r => LaunchKit.IsFor(r.Json, Member));
    }

    [Fact]
    public async Task TheGuardrailProbe_StillRuns_WithoutASignIn()
    {
        // The probe makes no model call: the model source is not asked (NotReady is for runs that may call the model).
        using var creds = new TempDb();
        var model = ModelIn(creds);
        await using var kit = await KitAsync(model);
        Assert.NotNull(new Modes(model).NotReady(AgentCli.YawbleAgent));
        var described = await kit.Launcher.DescribeAsync(AgentCli.YawbleAgent, null, null, Ct);
        Assert.Contains("YAWBLE_AGENT_GATEWAY_TOKEN", described.Headless.EnvNames);
        Assert.Contains("YAWBLE_AGENT_GATEWAY_URL", described.Headless.EnvNames);
        Assert.DoesNotContain("YAWBLE_AGENT_API_KEY", described.Headless.EnvNames);
        Assert.DoesNotContain("YAWBLE_AGENT_BASE_URL", described.Headless.EnvNames);
        Assert.Equal(CredentialMode.YawbleAgentGatewayModel, described.HeadlessMode);
    }

    [Fact]
    public async Task AgentsAllowed_AnAgentNotListedIsRefusedBeforeAnythingStarts_AndAListedOneRuns()
    {
        using var creds = new TempDb();
        await using var kit = await KitAsync(SignedInModelIn(creds));
        var store = PolicyStoreIn(creds, kit);
        kit.Launcher.Policy = new PolicyView(store);
        store.Save(PolicyVersion(4, """{"agents.allowed":{"claude":["*"]}}"""));
        var layout = kit.Layout(Member, AgentCli.YawbleAgent);
        kit.Backend.Script = (_, p) => { p.Exit(0); return Task.CompletedTask; };

        await kit.Bus.PersonTellAsync("alpha", Member, "build it", ct: Ct);
        await kit.Bus.PersonTellAsync("alpha", "dev1", "build it", ct: Ct);
        var outcome = await kit.OutcomeAsync(Member);

        Assert.Equal(FailureClasses.StartFailed, Payload.Field(outcome, "failureClass"));
        Assert.Equal("Acme does not allow yawble-agent here. Choose an allowed one.", Payload.Field(outcome, "reason"));
        lock (kit.Gateways.Started) Assert.DoesNotContain(kit.Gateways.Started, g => g.Run.Member == Member);
        lock (kit.Backend.Requests) Assert.DoesNotContain(kit.Backend.Requests, r => LaunchKit.IsFor(r.Json, Member));
        Assert.False(File.Exists(AgentPresets.YawbleAgentPolicyPath(layout)));

        var claude = await kit.OutcomeAsync("dev1");
        Assert.NotEqual(FailureClasses.StartFailed, Payload.Field(claude, "failureClass"));
    }

    [Fact]
    public async Task AgentsAllowed_ANamedModelListRefusesARunThatWouldUseAnotherModel()
    {
        using var creds = new TempDb();
        await using var kit = await KitAsync(SignedInModelIn(creds));
        var store = PolicyStoreIn(creds, kit);
        kit.Launcher.Policy = new PolicyView(store);
        store.Save(PolicyVersion(4, """{"agents.allowed":{"claude":["not-a-model-dev1-has"],"yawble-agent":["*"]}}"""));
        kit.Backend.Script = (_, p) => { p.Exit(0); return Task.CompletedTask; };

        await kit.Bus.PersonTellAsync("alpha", "dev1", "build it", ct: Ct);
        var outcome = await kit.OutcomeAsync("dev1");

        Assert.Equal(FailureClasses.StartFailed, Payload.Field(outcome, "failureClass"));
        Assert.StartsWith("Acme does not allow claude", (string)Payload.Field(outcome, "reason")!);
        lock (kit.Backend.Requests) Assert.DoesNotContain(kit.Backend.Requests, r => LaunchKit.IsFor(r.Json, "dev1"));
    }
}