using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Yawble.Core.Agents;
using Yawble.Core.Bus;
using Yawble.Core.Credentials;
using Yawble.Core.Gateway;
using Yawble.Core.Ipc;
using Yawble.Core.Launch;
using Yawble.Core.Link;
using Yawble.Core.Ops;
using Yawble.Core.Policy;
using Yawble.Core.Provenance;
using Yawble.Core.Sandboxing;
using Yawble.Core.Tests.Agents;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Gateway;
using Yawble.Core.Tests.Launch;
using Xunit;

namespace Yawble.Core.Tests.Credentials;

/// <summary>
/// The permission macOS wants before Yawble may read Copilot's sign-in: agents.allowSignInRead asks for it, agents.detect
/// says it is missing, and every other part of the core only ever reads silently. A fake Keychain: no dialog opens.
/// </summary>
public class CopilotPermissionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Alice = "https://github.com:alice";
    private const string Sentence = "Yawble needs your permission to read GitHub Copilot's sign-in from the Keychain. Press \"Allow access\" in Settings, "
        + "then Agents, and choose Always Allow.";

    private readonly FakeMacKeychain _keychain = new();
    private readonly MacCopilotSignInReader _reader;

    public CopilotPermissionTests()
    {
        _keychain.Add(Alice, FakeSecrets.CopilotToken);
        _reader = new MacCopilotSignInReader(_keychain, TimeSpan.FromSeconds(20), () => MacCopilotSignInReaderTests.OwnProgram);
        SignInCatalog.CopilotReader = _reader;
    }

    // ------------------------------------------------------------------ agents.allowSignInRead

    private sealed class NoTerminal : IUpdateTerminal
    {
        public void Open(string title, IReadOnlyList<string> command) => throw new InvalidOperationException("no terminal is used");
    }

    private static AgentInfoRpc Rpc(LaunchKit kit, TimeSpan? limit = null) =>
        new(kit.Launcher, kit.Defaults, new ModelCatalog(), kit.Clis, kit.Records, new SqliteMemberDirectory(kit.Db.ConnectionString), new NoTerminal())
        {
            PermissionLimit = limit ?? TimeSpan.FromSeconds(20),
        };

    private static JsonObject Copilot() => new() { ["cli"] = "copilot" };

    private static async Task<string> AllowAsync(AgentInfoRpc rpc)
    {
        using var _ = Actor.Use(Actor.Window);
        var answer = (await rpc.DispatchAsync("agents.allowSignInRead", Copilot(), Ct))!.AsObject();
        Assert.Equal("result", Assert.Single(answer).Key); // no token, no account name
        return answer["result"]!.GetValue<string>();
    }

    [Theory]
    [InlineData((int)FakeMacKeychain.Person.Allow, "allowed")]
    [InlineData((int)FakeMacKeychain.Person.AlwaysAllow, "allowed")]
    [InlineData((int)FakeMacKeychain.Person.Deny, "denied")]
    public async Task ThePersonsAnswer_IsTheResult(int pressed, string result)
    {
        _keychain.Answer.SetResult((FakeMacKeychain.Person)pressed);
        await using var kit = await LaunchKit.StartAsync();
        Assert.Equal(result, await AllowAsync(Rpc(kit)));
        Assert.Equal(1, _keychain.Prompts);
    }

    [Fact]
    public async Task WithNoSignIn_ItIsNotFound_AndNothingIsAsked()
    {
        _keychain.Clear();
        await using var kit = await LaunchKit.StartAsync();
        Assert.Equal("notFound", await AllowAsync(Rpc(kit)));
        Assert.Equal(0, _keychain.Prompts);
    }

    [Fact]
    public async Task StartedByDotnet_ItIsNoAnswer_AndNothingIsAsked()
    {
        SignInCatalog.CopilotReader = new MacCopilotSignInReader(_keychain, TimeSpan.FromSeconds(20), () => "/usr/local/share/dotnet/dotnet");
        await using var kit = await LaunchKit.StartAsync();
        Assert.Equal("noAnswer", await AllowAsync(Rpc(kit)));
        Assert.Equal(0, _keychain.Prompts);
    }

    [Fact]
    public async Task NoAnswerInTime_ThenBusy_ThenTheLateAnswerCounts()
    {
        Assert.Equal(TimeSpan.FromSeconds(120), AgentInfoRpc.AllowSignInReadLimit);
        await using var kit = await LaunchKit.StartAsync();
        var rpc = Rpc(kit, TimeSpan.FromMilliseconds(500));
        Assert.Equal("noAnswer", await AllowAsync(rpc));
        Assert.True(_keychain.Open.Wait(TimeSpan.FromSeconds(20), Ct));
        Assert.Equal("busy", await AllowAsync(rpc));
        Assert.Equal(1, _keychain.Prompts);
        _keychain.Answer.SetResult(FakeMacKeychain.Person.Allow);
        Assert.True(SpinWait.SpinUntil(() => _reader.Read().Token is not null, TimeSpan.FromSeconds(20)));
    }

    [Theory]
    [InlineData(TargetOs.Windows)]
    [InlineData(TargetOs.Linux)]
    [InlineData(TargetOs.MacOS)] // while it is switched off
    public async Task WhereNothingIsEverAsked_ItIsNotNeeded(TargetOs os)
    {
        SignInCatalog.CopilotReader = os switch
        {
            TargetOs.Windows => new WindowsCopilotSignInReader(new NoHostCredentialReader()),
            TargetOs.Linux => new LinuxCopilotSignInReader(new FakeSecretService(), "/home/alice/.copilot", _ => null),
            _ => new NoCopilotSignInReader(), // what CopilotSignInReaders gives for a system that is off
        };
        Assert.Equal(os == TargetOs.Windows, CopilotSignInSystems.IsOn(os));
        await using var kit = await LaunchKit.StartAsync();
        Assert.Equal("notNeeded", await AllowAsync(Rpc(kit)));
        Assert.Equal((0, 0), (_keychain.Finds, _keychain.Prompts));
    }

    [Fact]
    public async Task OnlyCopilotIsAccepted()
    {
        await using var kit = await LaunchKit.StartAsync();
        using var _ = Actor.Use(Actor.Window);
        foreach (var p in new JsonObject?[] { null, new(), new() { ["cli"] = "claude" }, new() { ["cli"] = "Copilot" }, new() { ["cli"] = null }, new() { ["cli"] = 1 } })
            Assert.Equal("bad_params", (await Assert.ThrowsAsync<RpcException>(() => Rpc(kit).DispatchAsync("agents.allowSignInRead", p, Ct))).Code);
        Assert.Equal(0, _keychain.Prompts);
    }

    [Fact]
    public async Task OnlyTheComputersOwnWindowMayAsk()
    {
        await using var kit = await LaunchKit.StartAsync();
        var rpc = Rpc(kit);
        foreach (var actor in new[] { Actor.CloudViewer("v"), Actor.CloudViewer("v", "read"), new Actor(Actor.Concierge, null), new Actor(Actor.Agent, null),
                     new Actor(Actor.Trigger, null), new Actor(Actor.Host, null), Actor.ExternalClient("x") })
        {
            using var _ = Actor.Use(actor);
            var e = await Assert.ThrowsAsync<RpcException>(() => rpc.DispatchAsync("agents.allowSignInRead", Copilot(), Ct));
            Assert.Equal("forbidden", e.Code);
            if (actor.Via == Actor.Cloud) Assert.Equal(RemoteAccess.AllowSignInReadRefusal, e.Message);
        }
        Assert.Equal("forbidden", (await Assert.ThrowsAsync<RpcException>(() => rpc.DispatchAsync("agents.allowSignInRead", Copilot(), Ct))).Code); // nobody named
        Assert.Equal((0, 0), (_keychain.Finds, _keychain.Prompts));
    }

    // ------------------------------------------------------------------ agents.detect

    private static DetectedCli Cli(CliSignIn signIn) => TestClis.Found("copilot", "/usr/local/bin/copilot", [], []) with { SignIn = signIn };

    private static async Task<JsonObject> DetectAsync(CliSignIn signIn) =>
        (await new RpcDispatcher(new SandboxPlatformInfo(), () => [], agents: new FakeCliDetector(Cli(signIn))).DispatchAsync("agents.detect", null, Ct))!
            .AsArray().Single()!["signIn"]!.AsObject();

    [Fact]
    public async Task Detection_SaysPermissionIsNeeded_AndNoLongerOnceItIsGiven()
    {
        var row = await DetectAsync(SignInCatalog.Copilot(_reader));
        Assert.True(row["needsPermission"]!.GetValue<bool>());
        Assert.Equal(("not-signed-in", Sentence), (row["status"]!.GetValue<string>(), row["detail"]!.GetValue<string>()));

        _keychain.Permit(Alice);
        row = await DetectAsync(SignInCatalog.Copilot(_reader));
        Assert.False(row["needsPermission"]!.GetValue<bool>());
        Assert.Equal("signed-in", row["status"]!.GetValue<string>());
        Assert.DoesNotContain(FakeSecrets.CopilotToken, row.ToJsonString());

        _keychain.Clear();
        row = await DetectAsync(SignInCatalog.Copilot(_reader));
        Assert.False(row["needsPermission"]!.GetValue<bool>()); // not signed in is not a matter of permission
        Assert.Equal(0, _keychain.Prompts);
    }

    [Fact]
    public async Task NeedsPermission_IsFalse_OnTheOtherSystems_AndWhileMacOSIsOff()
    {
        var mac = SignInCatalog.Copilot(new FakeHost(TargetOs.MacOS, "/Users/alice").Host());
        var linux = SignInCatalog.Copilot(new LinuxCopilotSignInReader(new FakeSecretService().Add("/1", Alice, "x"), "/home/alice/.copilot", _ => null));
        var windows = SignInCatalog.Copilot(new WindowsCopilotSignInReader(new NoHostCredentialReader()));
        foreach (var signIn in new[] { mac, linux, windows })
            Assert.False((await DetectAsync(signIn))["needsPermission"]!.GetValue<bool>());
        Assert.Equal(0, _keychain.Finds);
    }

    // ------------------------------------------------------------------ everyone else reads silently

    private sealed class NoSystem : IDoctorSystem
    {
        public string QuickCheck() => "ok";
        public IReadOnlyList<string> AppliedMigrations() => [];
        public IReadOnlyList<string> ShippedMigrations() => [];
        public long FreeBytesOnDataDrive() => long.MaxValue;
        public IReadOnlyDictionary<string, long> TeamFolderSizes() => new Dictionary<string, long>();
        public long LogBytes() => 0;
        public SandboxState Sandbox() => new(null, "done", null, null);
        public LinkState Link() => new("off", null);
    }

    /// <summary>Detection as it runs on a Mac: each call looks at the Keychain again (the app's start and Health do the same).</summary>
    private sealed class MacDetector(ICopilotSignInReader reader) : ICliDetector
    {
        public Task<IReadOnlyList<DetectedCli>> DetectAllAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DetectedCli>>([Cli(SignInCatalog.Copilot(reader))]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // while the person is being asked
    public async Task DetectionReadinessHealthAndTheModelList_NeverAsk_AndNeverWaitForTheDialog(bool dialogOpen)
    {
        var asking = Task.FromResult(CopilotPermission.NoAnswer);
        if (dialogOpen)
        {
            asking = _reader.AskAsync(TimeSpan.FromMinutes(2), Ct);
            Assert.True(_keychain.Open.Wait(TimeSpan.FromSeconds(20), Ct));
        }
        var clis = new MacDetector(_reader);
        Assert.True((await clis.DetectAllAsync(Ct)).Single().SignIn!.NeedsPermission);

        var choice = (await AgentReadiness.ChoicesAsync(clis, Ct)).Single(c => c.Cli == AgentClis.Copilot);
        Assert.Equal(new AgentChoice(AgentClis.Copilot, false, Sentence), choice);

        var health = await new DoctorService(new NoSystem(), null, clis, null, null, null).CheckAgentsAsync(Ct);
        Assert.Contains("needs your permission in Settings, then Agents: copilot", health.Detail);
        Assert.DoesNotContain("not signed in", health.Detail);

        var before = (_keychain.Finds, _keychain.SilentReads);
        Assert.NotEmpty((await new ModelCatalog().ListAsync(AgentCli.Copilot, true, Ct)).Models);
        Assert.Equal(before, (_keychain.Finds, _keychain.SilentReads)); // the model list needs no sign-in at all

        Assert.Equal(dialogOpen ? 1 : 0, _keychain.Prompts);
        Assert.Equal(!dialogOpen, asking.IsCompleted);
        _keychain.Answer.TrySetResult(FakeMacKeychain.Person.Deny);
        await asking;
    }

    private sealed class CopilotHeld : ICredentialModes
    {
        public CredentialMode? ModeFor(AgentCli cli) => AgentPresets.HostSignInMode(cli);
    }

    [Theory]
    [InlineData(RunKind.Headless, true)]
    [InlineData(RunKind.Interactive, true)]
    [InlineData(RunKind.Headless, false)] // permission went away between the detection and the read
    [InlineData(RunKind.Interactive, false)]
    public async Task ARunOrTerminalSession_WithoutPermission_IsRefusedOnce_BeforeTheSandbox(RunKind kind, bool detected)
    {
        await using var kit = await LaunchKit.StartAsync(credentials: new CopilotHeld());
        ((FakeCliDetector)kit.Clis).Replace(TestClis.StandIn(kit.Root, kit.Host.Home, "copilot") with
        {
            SignIn = detected ? SignInCatalog.Copilot(_reader) : new CliSignIn(SignInStatus.SignedIn, "", [], new Dictionary<string, string>()),
        });
        await kit.Bus.AddMemberAsync("alpha", "mcopilot", "copilot", Ct);
        var before = _keychain.SilentReads;
        var outcome = await kit.Launcher.RunAsync(new LaunchRequest("alpha", "mcopilot", kind, "hi", null, PtySize.Default), Ct);
        Assert.Equal((RunEnd.StartFailed, Sentence), (outcome.End, outcome.Reason));
        Assert.Empty(kit.Backend.Requests);
        Assert.Equal(detected ? 0 : 1, _keychain.SilentReads - before);
        Assert.Equal(0, _keychain.Prompts);
    }

    [Fact]
    public async Task AMembersRun_WithoutPermission_FailsWithTheSentence_AndIsNotTriedAgain()
    {
        await using var kit = await LaunchKit.StartAsync(credentials: new CopilotHeld());
        ((FakeCliDetector)kit.Clis).Replace(TestClis.StandIn(kit.Root, kit.Host.Home, "copilot") with { SignIn = SignInCatalog.Copilot(_reader) });
        await kit.Bus.AddMemberAsync("alpha", "mcopilot", "copilot", Ct);
        await kit.Bus.PersonTellAsync("alpha", "mcopilot", "build it", ct: Ct);
        var outcome = await kit.OutcomeAsync("mcopilot");
        Assert.Equal((MessageTypes.Failed, Sentence), (outcome.Type, Payload.Field(outcome, "reason")));
        await Task.Delay(500, Ct);
        Assert.Single(kit.Records.Recent("alpha", "mcopilot", 10, null));
        Assert.Empty(kit.Backend.Requests);
    }

    [Fact]
    public async Task AGatewayRequest_WithoutPermission_IsRefusedAtOnce_AndPassesOnceAllowed_WithoutTheTokenInAnyLog()
    {
        await using var f = await GatewayFixture.StartAsync(copilotFromReader: true);
        f.Upstream.ReleaseStream();
        await using var gateway = f.StartRun(1, vhosts: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Vhosts.Copilot }, copilotFromHost: true);
        using var http = ProxyClient.For(gateway);

        var asking = _reader.AskAsync(TimeSpan.FromMinutes(2), Ct);
        Assert.True(_keychain.Open.Wait(TimeSpan.FromSeconds(20), Ct));
        var (status, body) = await AskAsync(http, gateway); // answered while the dialog is still open
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.Contains("needs your permission to read GitHub Copilot", body);
        Assert.Empty(f.Upstream.Requests);
        Assert.False(asking.IsCompleted);

        _keychain.Answer.SetResult(FakeMacKeychain.Person.Allow);
        Assert.Equal(CopilotPermission.Allowed, await asking);
        for (var i = 0; i < 3; i++) Assert.Equal(HttpStatusCode.OK, (await AskAsync(http, gateway)).Status);
        Assert.All(f.Upstream.Requests, r => Assert.Equal("Bearer " + FakeSecrets.CopilotToken, r.Authorization));

        f.Upstream.RefuseAll = true; // GitHub refuses the token: it is dropped, and the button is needed again
        (status, body) = await AskAsync(http, gateway);
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.DoesNotContain(FakeSecrets.CopilotToken, body);
        f.Upstream.RefuseAll = false;
        Assert.Contains("needs your permission", (await AskAsync(http, gateway)).Body);
        Assert.Equal(1, _keychain.Prompts);
        Assert.DoesNotContain(f.Log.Read(1), e => ((e.Detail ?? "") + e.Target).Contains(FakeSecrets.CopilotToken));
    }

    private static async Task<(HttpStatusCode Status, string Body)> AskAsync(HttpClient http, RunGateway gateway)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://{Vhosts.Copilot}/responses")
        {
            Content = new StringContent("{\"model\":\"fake\"}", Encoding.UTF8, "application/json"),
            Headers = { Authorization = new AuthenticationHeaderValue("Bearer", AgentPresets.CopilotPlaceholder(gateway.Token.Value)) },
        };
        using var response = await http.SendAsync(request, Ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
    }

    /// <summary>The read that may ask has one caller in the whole core: the button's method.</summary>
    [Fact]
    public void NothingButTheButtonsMethod_CanAskThePerson()
    {
        var src = Path.Combine(Binaries.RepoRoot, "core", "src");
        var uses = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Select(f => (File: Path.GetRelativePath(src, f).Replace('\\', '/'), Path: f))
            .Where(f => !f.File.Contains("/obj/") && !f.File.Contains("/bin/"))
            .SelectMany(f => Regex.Matches(File.ReadAllText(f.Path), @"\b(ReadAsking|ICopilotSignInPermission)\b").Select(m => $"{f.File}: {m.Value}"))
            .Distinct().Order(StringComparer.Ordinal);
        Assert.Equal(
        [
            "Yawble.Core/Agents/AgentInfoRpc.cs: ICopilotSignInPermission",
            "Yawble.Core/Credentials/MacCopilotSignInReader.cs: ICopilotSignInPermission",
            "Yawble.Core/Credentials/MacCopilotSignInReader.cs: ReadAsking",
            "Yawble.Core/Credentials/MacKeychainItems.cs: ReadAsking",
        ], uses);
    }
}
