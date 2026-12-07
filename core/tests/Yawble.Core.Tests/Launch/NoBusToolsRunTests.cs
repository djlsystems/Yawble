using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Credentials;
using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Gateway;
using Xunit;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// A headless bus run whose agent never listed or called the bus's MCP tools ends failed with a reason that says so,
/// whatever the CLI; a run that reached the tools, a run with no bus server behind it, a run that failed for another
/// reason and an interactive session keep their own outcome. The gateway is the fake with the real MCP bus server behind it.
/// Copilot runs on its gateway-held sign-in: its launch first asks GitHub whether the stored token is accepted, and that
/// answer is faked here (<see cref="CopilotSignInCheck.Send"/>), so no request leaves the process and no real token is held.
/// The check does not depend on the CLI (the bus server and the bus runner decide it).
/// Antigravity's and Copilot's sign-ins are read from the host credential store, faked here, so the class runs in the
/// store's collection (which also keeps the swapped GitHub answer to this class).
/// </summary>
[Collection(SignInStoreCollection.Name)]
public class NoBusToolsRunTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string CopilotTarget = "https://github.com:fake-login" + Yawble.Core.Agents.SignInCatalog.CopilotTargetSuffix;

    private readonly Yawble.Core.Credentials.IHostCredentialReader _storeBefore = Yawble.Core.Agents.SignInCatalog.Store;
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _sendBefore = CopilotSignInCheck.Send;
    private readonly int _realRequestsBefore = CopilotSignInCheck.RealRequests;
    private readonly FakeGitHub _gitHub = new();

    public NoBusToolsRunTests()
    {
        Yawble.Core.Agents.SignInCatalog.Store = new PrefixKeychain()
            .Set(Yawble.Core.Agents.SignInCatalog.AntigravityTarget,
                """{"access_token":"fake-agy-access","token_type":"Bearer","refresh_token":"fake-agy-refresh","expiry":"2099-01-01T00:00:00Z"}""")
            .Set(CopilotTarget, FakeSecrets.CopilotToken);
        CopilotSignInCheck.Send = _gitHub.SendAsync;
    }

    public void Dispose()
    {
        Yawble.Core.Agents.SignInCatalog.Store = _storeBefore;
        CopilotSignInCheck.Send = _sendBefore;
    }

    /// <summary>A stand-in credential store whose Targets takes CredEnumerate's "prefix*" form, as Copilot's lookup uses.</summary>
    private sealed class PrefixKeychain : Yawble.Core.Credentials.IHostCredentialReader
    {
        private readonly Dictionary<string, string> _items = new(StringComparer.Ordinal);

        public PrefixKeychain Set(string target, string value)
        {
            lock (_items) _items[target] = value;
            return this;
        }

        public IReadOnlyList<string> Targets(string filter)
        {
            lock (_items)
                return filter.EndsWith('*')
                    ? [.. _items.Keys.Where(k => k.StartsWith(filter[..^1], StringComparison.OrdinalIgnoreCase))]
                    : _items.ContainsKey(filter) ? [filter] : [];
        }

        public string? Read(string target)
        {
            lock (_items) return _items.GetValueOrDefault(target);
        }
    }

    /// <summary>GitHub's answer to the sign-in check, faked: it records each request and answers 200, or 401 when rejecting.</summary>
    private sealed class FakeGitHub
    {
        public bool Rejects { get; set; }
        public List<(string Method, string Url, string? Authorization)> Requests { get; } = [];

        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (Requests) Requests.Add((request.Method.Method, request.RequestUri!.ToString(), request.Headers.Authorization?.ToString()));
            return Task.FromResult(new HttpResponseMessage(Rejects ? HttpStatusCode.Unauthorized : HttpStatusCode.OK));
        }

        public List<(string Method, string Url, string? Authorization)> Seen()
        {
            lock (Requests) return [.. Requests];
        }
    }

    /// <summary>The check ran once, against the fake, with the fake held token; nothing reached the real client.</summary>
    private void AssertCheckedOnlyAgainstTheFake(AgentCli cli)
    {
        if (cli == AgentCli.Copilot)
            Assert.Equal([("GET", "https://api.github.com/user", "token " + FakeSecrets.CopilotToken)], _gitHub.Seen());
        else
            Assert.Empty(_gitHub.Seen());
        Assert.Equal(_realRequestsBefore, CopilotSignInCheck.RealRequests);
    }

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
        foreach (var cli in new[] { AgentCli.Codex, AgentCli.Antigravity, AgentCli.Copilot, AgentCli.YawbleAgent })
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
    [InlineData(AgentCli.Copilot)]
    [InlineData(AgentCli.YawbleAgent)]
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
        AssertCheckedOnlyAgainstTheFake(cli);
    }

    [Fact]
    public async Task ACopilotRunWhoseSignInGitHubRejects_FailsBeforeItStarts_WithTheExpiredReason()
    {
        _gitHub.Rejects = true;
        await using var kit = await KitAsync();
        var member = MemberOf(AgentCli.Copilot);
        kit.Backend.Script = (_, p) => { p.Exit(0); return Task.CompletedTask; };
        await kit.Bus.PersonTellAsync("alpha", member, "build it", ct: Ct);
        var outcome = await kit.OutcomeAsync(member);

        Assert.Equal(MessageTypes.Failed, outcome.Type);
        Assert.Equal(CopilotSignInCheck.Expired, Payload.Field(outcome, "reason"));
        Assert.DoesNotContain("did not load Yawble's tools", Payload.Field(outcome, "reason"));
        // Stopped before the run: no gateway, no sandbox.
        lock (kit.Gateways.Started) Assert.DoesNotContain(kit.Gateways.Started, g => g.Run.Member == member);
        Assert.Empty(kit.Backend.Requests);
        AssertCheckedOnlyAgainstTheFake(AgentCli.Copilot);
    }

    [Fact]
    public void TheCheckWasTheRealOneWhenThisTestStarted_AndTheFakeIsInItsPlaceNow()
    {
        // Every class that swaps it puts the real one back, so the next class finds the real check.
        Assert.Same(CopilotSignInCheck.RealSend, _sendBefore);
        Assert.NotSame(CopilotSignInCheck.RealSend, CopilotSignInCheck.Send);
    }

    [Theory]
    [InlineData(AgentCli.Claude)]
    [InlineData(AgentCli.Codex)]
    [InlineData(AgentCli.Antigravity)]
    [InlineData(AgentCli.Copilot)]
    [InlineData(AgentCli.YawbleAgent)]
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
        AssertCheckedOnlyAgainstTheFake(cli);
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
