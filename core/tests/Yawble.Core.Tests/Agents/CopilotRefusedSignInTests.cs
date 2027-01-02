using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Yawble.Core.Agents;
using Yawble.Core.Bus;
using Yawble.Core.Credentials;
using Yawble.Core.Gateway;
using Yawble.Core.Ipc;
using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Tests.Credentials;
using Yawble.Core.Tests.Gateway;
using Yawble.Core.Tests.Launch;
using Xunit;

namespace Yawble.Core.Tests.Agents;

/// <summary>
/// A Copilot sign-in GitHub refused: the window's view (agents.detect) says it has expired, whether the readiness check,
/// a run's start or a run's model call learnt it, until another token is stored or GitHub accepts that one again.
/// </summary>
public class CopilotRefusedSignInTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string Token = FakeSecrets.CopilotToken;
    private static readonly string NewToken = FakeSecrets.CopilotToken + "2";

    private HttpStatusCode _gitHub = HttpStatusCode.Unauthorized;
    private int _gitHubCalls;
    private readonly Store _store = new() { Token = Token };

    public CopilotRefusedSignInTests()
    {
        CopilotRefusedSignIn.Current = new CopilotRefusedSignIn(); // this test's own memory
        CopilotSignInCheck.Send = (_, _) =>
        {
            _gitHubCalls++;
            return Task.FromResult(new HttpResponseMessage(_gitHub));
        };
        SignInCatalog.CopilotReader = new WindowsCopilotSignInReader(_store);
    }

    private sealed class Store : IHostCredentialReader
    {
        private const string Target = "https://github.com:alice" + SignInCatalog.CopilotTargetSuffix;
        public string? Token { get; set; }
        /// <summary>The token the store holds from the second read on: a new sign-in made while a request is under way.</summary>
        public string? NextToken { get; set; }
        public IReadOnlyList<string> Targets(string filter) => Token is null ? [] : [Target];

        public string? Read(string target)
        {
            var read = Token;
            if (NextToken is not null) (Token, NextToken) = (NextToken, null);
            return read;
        }
    }

    /// <summary>Copilot's own detection of the sign-in, whatever reader the test put in its place.</summary>
    private sealed class Computer : ICliDetector
    {
        public Task<IReadOnlyList<DetectedCli>> DetectAllAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<DetectedCli>>(
            [TestClis.Found("copilot", "/c/copilot", [], []) with { SignIn = SignInCatalog.Copilot(SignInCatalog.CopilotReader) }]);

        public async Task<DetectedCli?> DetectOneAsync(string cliId, CancellationToken ct) =>
            (await DetectAllAsync(ct)).FirstOrDefault(c => c.CliId == cliId);
    }

    private static readonly Computer Here = new();

    private static async Task<CliSignIn> WindowAsync() =>
        (await new GatewaySignInOverlay(Here, null).DetectAllAsync(Ct)).Single().SignIn!;

    private static async Task AssertExpiredAsync()
    {
        var signIn = await WindowAsync();
        Assert.Equal((SignInStatus.NotSignedIn, "expired", CopilotSignInCheck.Expired), (signIn.Status, signIn.Reason, signIn.Detail));
        // Only the window's view: the plain detection still says signed in, so a run is never stopped before it asks GitHub.
        Assert.Equal(SignInStatus.SignedIn, (await Here.DetectAllAsync(Ct)).Single().SignIn!.Status);
    }

    private static async Task AssertSignedInAsync()
    {
        var signIn = await WindowAsync();
        Assert.Equal((SignInStatus.SignedIn, null), (signIn.Status, signIn.Reason));
    }

    private static async Task<AgentChoice> ReadinessAsync() =>
        (await AgentReadiness.ChoicesAsync(Here, Ct)).Single(c => c.Cli == AgentClis.Copilot);

    // ------------------------------------------------------------------ the three places

    [Fact]
    public async Task RefusedInTheReadinessCheck_TheWindowSaysExpired()
    {
        await AssertSignedInAsync();
        Assert.Equal(CopilotSignInCheck.Expired, (await ReadinessAsync()).Detail);
        await AssertExpiredAsync();
    }

    private sealed class CopilotHeld : ICredentialModes
    {
        public CredentialMode? ModeFor(AgentCli cli) => AgentPresets.HostSignInMode(cli);
    }

    [Fact]
    public async Task RefusedAtARunsStart_TheWindowSaysExpired_AndTheNextRunStillAsksGitHub()
    {
        await using var kit = await LaunchKit.StartAsync(credentials: new CopilotHeld());
        ((FakeCliDetector)kit.Clis).Replace(TestClis.StandIn(kit.Root, kit.Host.Home, "copilot") with { SignIn = (await Here.DetectAllAsync(Ct)).Single().SignIn });
        await kit.Bus.AddMemberAsync("alpha", "mcopilot", "copilot", Ct);
        kit.Backend.Script = (_, p) => { p.Exit(0); return Task.CompletedTask; };
        Task<LaunchOutcome> RunAsync() => kit.Launcher.RunAsync(new LaunchRequest("alpha", "mcopilot", RunKind.Headless, "hi", null, PtySize.Default), Ct);

        var refused = await RunAsync();
        Assert.Equal((RunEnd.StartFailed, CopilotSignInCheck.Expired), (refused.End, refused.Reason));
        await AssertExpiredAsync();

        _gitHub = HttpStatusCode.OK;
        Assert.Equal(RunEnd.Completed, (await RunAsync()).End);
        await AssertSignedInAsync();
    }

    private static readonly IReadOnlySet<string> CopilotOnly = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Vhosts.Copilot };

    private static async Task<HttpStatusCode> ModelCallAsync(RunGateway gateway)
    {
        using var http = ProxyClient.For(gateway);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"http://{Vhosts.Copilot}/models");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AgentPresets.CopilotPlaceholder(gateway.Token.Value));
        using var response = await http.SendAsync(request, Ct);
        await response.Content.ReadAsStringAsync(Ct);
        return response.StatusCode;
    }

    [Fact]
    public async Task RefusedOnARunsModelCall_TheWindowSaysExpired_UntilGitHubAnswersThatTokenAgain()
    {
        await using var f = await GatewayFixture.StartAsync(copilotFromReader: true);
        await using var gateway = f.StartRun(1, vhosts: CopilotOnly, copilotFromHost: true);
        f.Upstream.RefuseAll = true;
        Assert.Equal(HttpStatusCode.Unauthorized, await ModelCallAsync(gateway));
        await AssertExpiredAsync();

        f.Upstream.RefuseAll = false;
        Assert.Equal(HttpStatusCode.OK, await ModelCallAsync(gateway));
        await AssertSignedInAsync();
    }

    [Fact]
    public async Task ANewSignInMadeWhileTheRefusedRequestWasUnderWay_IsNotMarked()
    {
        await using var f = await GatewayFixture.StartAsync(copilotFromReader: true);
        await using var gateway = f.StartRun(2, vhosts: CopilotOnly, copilotFromHost: true);
        f.Upstream.RefuseAll = true;
        _store.NextToken = NewToken; // the request is sent with the old token, and the store holds the new one right after
        Assert.Equal(HttpStatusCode.Unauthorized, await ModelCallAsync(gateway));
        Assert.Equal("Bearer " + Token, Assert.Single(f.Upstream.Requests).Authorization);
        await AssertSignedInAsync();
    }

    // ------------------------------------------------------------------ what clears it, and what it says

    [Fact]
    public async Task ANewToken_ClearsIt()
    {
        await ReadinessAsync();
        await AssertExpiredAsync();
        _store.Token = NewToken;
        await AssertSignedInAsync();
    }

    [Fact]
    public async Task TheCheckAcceptingThatTokenAgain_ClearsIt()
    {
        await ReadinessAsync();
        _gitHub = HttpStatusCode.OK;
        Assert.True((await ReadinessAsync()).Ready);
        await AssertSignedInAsync();
    }

    [Fact]
    public async Task TheAnswerHoldsNeitherTheTokenNorAHashOfIt_AndDetectingAsksGitHubNothing()
    {
        await ReadinessAsync();
        var calls = _gitHubCalls;
        var dispatcher = new RpcDispatcher(new SandboxPlatformInfo(), () => [], agents: new GatewaySignInOverlay(Here, null));
        var answer = (await dispatcher.DispatchAsync("agents.detect", null, Ct))!.ToJsonString();
        Assert.Contains("\"reason\":\"expired\"", answer);
        var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(Token));
        foreach (var secret in new[] { Token, Convert.ToHexString(hash), Convert.ToBase64String(hash) })
            Assert.DoesNotContain(secret, answer, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(calls, _gitHubCalls);
    }

    [Fact]
    public async Task OnAMacThatNeedsPermission_ThatStays()
    {
        var keychain = new FakeMacKeychain();
        keychain.Add("https://github.com:alice", Token);
        keychain.Permit("https://github.com:alice");
        SignInCatalog.CopilotReader = new MacCopilotSignInReader(keychain);
        await ReadinessAsync();
        await AssertExpiredAsync();

        var locked = new FakeMacKeychain();
        locked.Add("https://github.com:alice", Token);
        SignInCatalog.CopilotReader = new MacCopilotSignInReader(locked);
        var signIn = await WindowAsync();
        Assert.Equal((true, null, CopilotTokenRead.PermissionText), (signIn.NeedsPermission, signIn.Reason, signIn.Detail));
    }
}
