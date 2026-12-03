using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// A headless bus run whose agent never listed or called the bus's MCP tools ends failed with a reason that says so,
/// whatever the CLI; a run that reached the tools, a run with no bus server behind it, a run that failed for another
/// reason and an interactive session keep their own outcome. The gateway is the fake with the real MCP bus server behind it.
/// Copilot is not launched here: its launch first asks api.github.com whether the stored token is accepted, and these
/// tests make no real network call. The check does not depend on the CLI (the bus server and the bus runner decide it).
/// Antigravity's sign-in is read from the host credential store, faked here, so the class runs in the store's collection.
/// </summary>
[Collection(SignInStoreCollection.Name)]
public class NoBusToolsRunTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly Yawble.Core.Credentials.IHostCredentialReader _storeBefore = Yawble.Core.Agents.SignInCatalog.Store;

    public NoBusToolsRunTests() =>
        Yawble.Core.Agents.SignInCatalog.Store = new Credentials.FakeKeychain().Set(Yawble.Core.Agents.SignInCatalog.AntigravityTarget,
            """{"access_token":"fake-agy-access","token_type":"Bearer","refresh_token":"fake-agy-refresh","expiry":"2099-01-01T00:00:00Z"}""");

    public void Dispose() => Yawble.Core.Agents.SignInCatalog.Store = _storeBefore;

    /// <summary>Each CLI on the sign-in the app gives it on this computer.</summary>
    private sealed class EachCliModes : ICredentialModes
    {
        public CredentialMode? ModeFor(AgentCli cli) => cli switch
        {
            AgentCli.Claude => CredentialMode.ClaudeSubscription,
            AgentCli.Grok => CredentialMode.GrokLogin,
            _ => AgentPresets.HostSignInMode(cli),
        };
    }

    private static async Task<LaunchKit> KitAsync()
    {
        var kit = await LaunchKit.StartAsync(credentials: new EachCliModes());
        kit.Gateways.ServeBus = true;
        foreach (var cli in new[] { AgentCli.Codex, AgentCli.Antigravity })
        {
            // Installed and signed in (the gateway is a fake: it reads no sign-in).
            ((Agents.FakeCliDetector)kit.Clis).Replace(Agents.TestClis.StandIn(kit.Root, kit.Host.Home, cli.Id()) with
            {
                SignIn = new Yawble.Core.Agents.CliSignIn(Yawble.Core.Agents.SignInStatus.SignedIn, "", [], new Dictionary<string, string>()),
            });
            await kit.Bus.AddMemberAsync("alpha", "m" + cli.Id(), cli.Id(), Ct);
        }
        return kit;
    }

    private static string MemberOf(AgentCli cli) => cli switch
    {
        AgentCli.Claude => "dev1",
        AgentCli.Grok => "dev2",
        _ => "m" + cli.Id(),
    };

    private static FakeGatewayFactory.FakeGateway GatewayOf(LaunchKit kit, string member)
    {
        lock (kit.Gateways.Started) return kit.Gateways.Started.Last(g => g.Run.Member == member);
    }

    private static Task<Yawble.Core.Gateway.BusReply> PostAsync(FakeGatewayFactory.FakeGateway gateway, int id, string method, JsonObject? @params = null) =>
        gateway.Bus!.HandleAsync(Encoding.UTF8.GetBytes(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = @params ?? new JsonObject(),
        }.ToJsonString()), Ct);

    [Theory]
    [InlineData(AgentCli.Claude)]
    [InlineData(AgentCli.Grok)]
    [InlineData(AgentCli.Codex)]
    [InlineData(AgentCli.Antigravity)]
    public async Task ARunWhoseAgentNeverReachedTheBusTools_Fails_WithAReasonThatSaysSo_AndTheManagerIsToldIt(AgentCli cli)
    {
        await using var kit = await KitAsync();
        var member = MemberOf(cli);
        // The agent says its team tools are not there and exits 0, as a CLI that blocked the MCP server does.
        kit.Backend.Script = (req, p) =>
        {
            p.Exit(0);
            return Task.CompletedTask;
        };
        await kit.Bus.PersonTellAsync("alpha", member, "build it", ct: Ct);
        var outcome = await kit.OutcomeAsync(member);

        Assert.Equal(MessageTypes.Failed, outcome.Type);
        Assert.Equal(SandboxAgentRunner.NoBusToolsReason(member), Payload.Field(outcome, "reason"));
        Assert.Equal(FailureClasses.Failed, Payload.Field(outcome, "failureClass"));
        Assert.Contains("did not load Yawble's tools", Payload.Field(outcome, "reason"));
        Assert.False(GatewayOf(kit, member).Bus is null, "the run had the bus server behind it");
        // The Manager reads it as a failed run, with the reason.
        Assert.Equal($"{member}'s run failed: {SandboxAgentRunner.NoBusToolsReason(member)}. It did not hand back.", BatchText.TextOf(outcome));
    }

    [Theory]
    [InlineData(AgentCli.Claude)]
    [InlineData(AgentCli.Codex)]
    [InlineData(AgentCli.Antigravity)]
    public async Task ARunWhoseAgentListedTheTools_ButDidNotHandBack_EndsAsBefore(AgentCli cli)
    {
        await using var kit = await KitAsync();
        var member = MemberOf(cli);
        kit.Backend.Script = async (req, p) =>
        {
            var gateway = GatewayOf(kit, member);
            await PostAsync(gateway, 1, "initialize", new JsonObject { ["protocolVersion"] = "2025-06-18" });
            var listed = await PostAsync(gateway, 2, "tools/list");
            Assert.Equal(200, listed.Status);
            p.Exit(0);
        };
        await kit.Bus.PersonTellAsync("alpha", member, "build it", ct: Ct);
        var outcome = await kit.OutcomeAsync(member);
        Assert.True(outcome.Type == MessageTypes.Completed, outcome.Payload);
        Assert.False(System.Text.Json.JsonDocument.Parse(outcome.Payload).RootElement.GetProperty("handedBack").GetBoolean());
        Assert.Null(Payload.Field(outcome, "reason"));
    }

    [Fact]
    public async Task ARunWhoseAgentOnlyCalledATool_Reached_TheTools()
    {
        await using var kit = await KitAsync();
        kit.Backend.Script = async (req, p) =>
        {
            var called = await PostAsync(GatewayOf(kit, "dev1"), 1, "tools/call",
                new JsonObject { ["name"] = "progress", ["arguments"] = new JsonObject { ["status"] = "working" } });
            Assert.Equal(200, called.Status);
            p.Exit(0);
        };
        await kit.Bus.PersonTellAsync("alpha", "dev1", "build it", ct: Ct);
        Assert.Equal(MessageTypes.Completed, (await kit.OutcomeAsync("dev1")).Type);
    }

    [Fact]
    public async Task AnInitializeAlone_IsNotReachingTheTools()
    {
        await using var kit = await KitAsync();
        kit.Backend.Script = async (req, p) =>
        {
            await PostAsync(GatewayOf(kit, "dev1"), 1, "initialize", new JsonObject { ["protocolVersion"] = "2025-06-18" });
            p.Exit(0);
        };
        await kit.Bus.PersonTellAsync("alpha", "dev1", "build it", ct: Ct);
        var outcome = await kit.OutcomeAsync("dev1");
        Assert.Equal(MessageTypes.Failed, outcome.Type);
        Assert.Equal(SandboxAgentRunner.NoBusToolsReason("dev1"), Payload.Field(outcome, "reason"));
    }

    [Fact]
    public async Task ARunThatFailedForAnotherReason_KeepsItsReason()
    {
        await using var kit = await KitAsync();
        kit.Gateways.RejectCredential = true;
        kit.Backend.Script = (_, p) => { p.Exit(0); return Task.CompletedTask; };
        await kit.Bus.PersonTellAsync("alpha", "dev2", "anything", ct: Ct);
        var outcome = await kit.OutcomeAsync("dev2");
        Assert.Equal(MessageTypes.Failed, outcome.Type);
        Assert.Equal(FailureClasses.Credential, Payload.Field(outcome, "failureClass"));
        Assert.Equal(GatewayVerdict.CredentialReason, Payload.Field(outcome, "reason"));
    }

    [Fact]
    public async Task ARunWithNoBusServerBehindIt_EndsAsBefore()
    {
        await using var kit = await LaunchKit.StartAsync(); // the fake gateway without the bus server
        kit.Backend.Script = (_, p) => { p.Exit(0); return Task.CompletedTask; };
        await kit.Bus.PersonTellAsync("alpha", "dev1", "build it", ct: Ct);
        Assert.Equal(MessageTypes.Completed, (await kit.OutcomeAsync("dev1")).Type);
    }

    [Fact]
    public async Task AnInteractiveSession_WithNoBusTools_EndsAsBefore()
    {
        await using var kit = await KitAsync();
        kit.Backend.Script = (_, p) => { p.Exit(0); return Task.CompletedTask; };
        var outcome = await kit.Launcher.RunAsync(new LaunchRequest("alpha", "dev1", RunKind.Interactive, null, null), Ct);
        Assert.Equal(RunEnd.Completed, outcome.End);
        Assert.Null(GatewayOf(kit, "dev1").Bus);
    }
}
