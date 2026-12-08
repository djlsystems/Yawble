using System.Text.Json.Nodes;
using Yawble.Core.Agents;
using Yawble.Core.Bus;
using Yawble.Core.Credentials;
using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Launch;
using Xunit;

namespace Yawble.Core.Tests.Agents.YawbleAgent;

/// <summary>
/// A Yawble Agent member's run through the launcher (fake sandbox, fake gateway, a stand-in yawble-agent): refused before
/// anything starts while its model source has no usable endpoint and key; otherwise launched with the gateway's model host
/// and the run token as its key, the bus in its MCP file, its own home with no Yawble Cloud sign-in in it (one left there is
/// removed before the run), and the real key nowhere in the request, the seeds or the run record.
/// </summary>
public sealed class YawbleAgentModelLaunchTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Key = "FAKE-foundry-key-for-tests-0000";
    private const string BaseUrl = "https://foundry-fake.services.ai.azure.com/openai/v1";
    private const string Member = "ya";

    /// <summary>Claude and Grok on the app's own test modes; Yawble Agent on its own, asking its model source as the app does.</summary>
    private sealed class Modes(YawbleAgentModel model) : ICredentialModes
    {
        private readonly HostSignInModes _host = new(model);

        public CredentialMode? ModeFor(AgentCli cli) => cli switch
        {
            AgentCli.Claude => CredentialMode.ClaudeSubscription,
            AgentCli.Grok => CredentialMode.GrokLogin,
            _ => AgentPresets.HostSignInMode(cli),
        };

        public string? NotReady(AgentCli cli) => _host.NotReady(cli);
    }

    /// <summary>The model source over its own credential store (a 0600 file in <paramref name="creds"/>'s folder).</summary>
    private static YawbleAgentModel ModelIn(TempDb creds) =>
        new(CredentialService.FileFallback(Path.Combine(creds.Dir, "creds"), creds.ConnectionString));

    private static async Task<LaunchKit> KitAsync(YawbleAgentModel model)
    {
        var kit = await LaunchKit.StartAsync(credentials: new Modes(model));
        ((FakeCliDetector)kit.Clis).Replace(TestClis.StandIn(kit.Root, kit.Host.Home, AgentClis.YawbleAgent));
        await kit.Bus.AddMemberAsync("alpha", Member, AgentClis.YawbleAgent, Ct);
        return kit;
    }

    [Fact]
    public async Task WithNoEndpointAndKey_TheRunIsRefusedBeforeLaunch_WithAClearReason()
    {
        using var creds = new TempDb();
        await using var kit = await KitAsync(ModelIn(creds));
        kit.Backend.Script = (_, p) => { p.Exit(0); return Task.CompletedTask; };
        await kit.Bus.PersonTellAsync("alpha", Member, "build it", ct: Ct);
        var outcome = await kit.OutcomeAsync(Member);

        Assert.Equal(MessageTypes.Failed, outcome.Type);
        Assert.Equal(FailureClasses.StartFailed, Payload.Field(outcome, "failureClass"));
        Assert.Equal($"Yawble Agent cannot run: {YawbleAgentModel.NotConfigured}", Payload.Field(outcome, "reason"));
        // Stopped before the run: no gateway, no sandbox for it.
        await kit.OutcomeAsync("Manager");
        lock (kit.Gateways.Started) Assert.DoesNotContain(kit.Gateways.Started, g => g.Run.Member == Member);
        lock (kit.Backend.Requests) Assert.DoesNotContain(kit.Backend.Requests, r => LaunchKit.IsFor(r.Json, Member));
    }

    [Fact]
    public async Task WithItsOwnKey_TheRunGetsTheGatewayHostAndThePlaceholder_NeverTheKey_AndNoCloudSignIn()
    {
        using var creds = new TempDb();
        var model = ModelIn(creds);
        await using var kit = await KitAsync(model);
        model.SetOwnKey(BaseUrl, Key);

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
        Assert.Equal("http://yawble-agent.yawble.internal", env["YAWBLE_AGENT_BASE_URL"]);
        Assert.Equal(gateway.RunToken, env["YAWBLE_AGENT_API_KEY"]);
        Assert.Equal(ModelCatalog.YawbleAgentModels[0], env["YAWBLE_AGENT_MODEL"]);
        Assert.Equal(AgentPresets.YawbleAgentHome(layout), env["YAWBLE_AGENT_HOME"]);
        Assert.DoesNotContain("YAWBLE_AGENT_CLOUD_SITE", env.Keys);
        Assert.DoesNotContain("YAWBLE_AGENT_BRAVE_API_KEY", env.Keys);
        // The gateway plan serves the bus and the agent's model host, nothing else.
        Assert.Equal([AgentPresets.BusHost, AgentPresets.YawbleAgentModelHost], gateway.Plan!.Vhosts.Select(v => v.Host));
        // The bus is in its MCP file (so its tools load), and no seed is a sign-in.
        var mcp = JsonNode.Parse(File.ReadAllText(AgentPresets.McpConfigPath(layout)))!["mcpServers"]!.AsObject();
        Assert.Equal(["bus"], mcp.Select(p => p.Key));
        Assert.False(Directory.Exists(AgentPresets.YawbleAgentHome(layout))
                     && Directory.EnumerateFiles(AgentPresets.YawbleAgentHome(layout), "cloud-token.json", SearchOption.AllDirectories).Any());

        // The key is nowhere the run or its record can show it.
        Assert.DoesNotContain(Key, request!.ToJsonString());
        Assert.DoesNotContain(Key, string.Join("\n", kit.Records.All().Select(r => r.ToString())));
        Assert.DoesNotContain(Key, outcome.Payload);
        foreach (var file in Directory.EnumerateFiles(layout.Workspace, "*", SearchOption.AllDirectories))
            Assert.DoesNotContain(Key, File.ReadAllText(file));
    }

    private const string CloudToken = "yat_FAKE-agent-token-for-tests-0000";

    [Fact]
    public async Task SignedInToYawbleCloud_TheRunGetsThePlaceholderOnly_AndTheTokenIsInNoFileEnvOrRecord()
    {
        using var creds = new TempDb();
        var store = CredentialService.FileFallback(Path.Combine(creds.Dir, "creds"), creds.ConnectionString);
        var model = new YawbleAgentModel(store) { CloudLink = () => YawbleCloudLink.From("https://cloud.example.com/", "inst-42", null) };
        store.Set(CredentialSlot.YawbleCloudAgentToken, CloudToken);
        store.Set(CredentialSlot.YawbleCloudAgentSite, "https://cloud.example.com/");
        model.UseMode(YawbleAgentModel.YawbleCloud);
        await using var kit = await KitAsync(model);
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
        Assert.Equal("http://yawble-agent.yawble.internal", env["YAWBLE_AGENT_BASE_URL"]);
        Assert.Equal(gateway.RunToken, env["YAWBLE_AGENT_API_KEY"]);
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
    public async Task SignedOutOfYawbleCloud_TheRunIsRefusedBeforeLaunch_WithTheSentence()
    {
        using var creds = new TempDb();
        var store = CredentialService.FileFallback(Path.Combine(creds.Dir, "creds"), creds.ConnectionString);
        var model = new YawbleAgentModel(store) { CloudLink = () => YawbleCloudLink.From("https://cloud.example.com/", "inst-42", null) };
        store.Set(CredentialSlot.YawbleCloudAgentToken, CloudToken);
        store.Set(CredentialSlot.YawbleCloudAgentSite, "https://cloud.example.com/");
        model.UseMode(YawbleAgentModel.YawbleCloud);
        model.CloudSignedOut();
        await using var kit = await KitAsync(model);
        kit.Backend.Script = (_, p) => { p.Exit(0); return Task.CompletedTask; };
        await kit.Bus.PersonTellAsync("alpha", Member, "build it", ct: Ct);
        var outcome = await kit.OutcomeAsync(Member);
        Assert.Equal(FailureClasses.StartFailed, Payload.Field(outcome, "failureClass"));
        Assert.Equal($"Yawble Agent cannot run: {YawbleAgentModel.CloudNotSignedIn}", Payload.Field(outcome, "reason"));
        lock (kit.Backend.Requests) Assert.DoesNotContain(kit.Backend.Requests, r => LaunchKit.IsFor(r.Json, Member));
    }

    [Fact]
    public async Task TheGuardrailProbe_StillRuns_WithoutAKey()
    {
        // The probe makes no model call: the model source is not asked (NotReady is for runs that may call the model).
        using var creds = new TempDb();
        var model = ModelIn(creds);
        await using var kit = await KitAsync(model);
        Assert.NotNull(new Modes(model).NotReady(AgentCli.YawbleAgent));
        var described = await kit.Launcher.DescribeAsync(AgentCli.YawbleAgent, null, null, Ct);
        Assert.Contains("YAWBLE_AGENT_API_KEY", described.Headless.EnvNames);
        Assert.Contains("YAWBLE_AGENT_BASE_URL", described.Headless.EnvNames);
        Assert.Equal(CredentialMode.YawbleAgentGatewayModel, described.HeadlessMode);
    }
}
