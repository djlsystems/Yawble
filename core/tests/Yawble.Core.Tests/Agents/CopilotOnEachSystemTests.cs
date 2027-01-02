using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Agents;
using Yawble.Core.Bus;
using Yawble.Core.Concierge;
using Yawble.Core.Credentials;
using Yawble.Core.Gateway;
using Yawble.Core.Ipc;
using Yawble.Core.Launch;
using Yawble.Core.Ops;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Credentials;
using Yawble.Core.Tests.Gateway;
using Yawble.Core.Tests.Launch;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Agents;

/// <summary>
/// GitHub Copilot in every place a person meets it, with the same assertions for Windows, macOS and Linux: Copilot's own
/// detector on a fake computer, that system's sign-in reader over a fake store, and GitHub's answer faked. Where a system is
/// switched off, a test of "on" gives the detected CLI the sign-in the switch would give it; the tests of "off" use the
/// detection as it is, for each system that is off. The runs start on the computer the tests run on: what each system's
/// sandbox is given is in CopilotProfileTests.
/// </summary>
public class CopilotOnEachSystemTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string OffText = "GitHub Copilot keeps its sign-in in the system keychain, which agents cannot use on this OS.";

    private HttpStatusCode _gitHub = HttpStatusCode.OK;

    public CopilotOnEachSystemTests() =>
        CopilotSignInCheck.Send = (_, _) => Task.FromResult(new HttpResponseMessage(_gitHub));

    public static TheoryData<TargetOs> Systems => new() { TargetOs.Windows, TargetOs.MacOS, TargetOs.Linux };

    /// <summary>
    /// The systems that are switched off now. The tests of "off" go through them in a loop, not as a theory: once every
    /// system is on there is none left, and a theory without data fails.
    /// </summary>
    private static IEnumerable<TargetOs> SystemsOff =>
        new[] { TargetOs.Windows, TargetOs.MacOS, TargetOs.Linux }.Where(os => !CopilotSignInSystems.IsOn(os));

    public static TheoryData<TargetOs, RunKind> Runs
    {
        get
        {
            var data = new TheoryData<TargetOs, RunKind>();
            foreach (var os in new[] { TargetOs.Windows, TargetOs.MacOS, TargetOs.Linux })
                foreach (var kind in new[] { RunKind.Headless, RunKind.Interactive }) data.Add(os, kind);
            return data;
        }
    }

    // ------------------------------------------------------------------ the computer

    private sealed class WindowsStore(string? token) : IHostCredentialReader
    {
        private const string Target = "https://github.com:alice" + SignInCatalog.CopilotTargetSuffix;
        public IReadOnlyList<string> Targets(string filter) => token is null ? [] : [Target];
        public string? Read(string target) => target == Target ? token : null;
    }

    /// <summary>A computer with Copilot installed. Each detection looks again, as the app's does.</summary>
    private sealed class Computer(TargetOs os, bool on, ICopilotSignInReader reader) : ICliDetector
    {
        public async Task<IReadOnlyList<DetectedCli>> DetectAllAsync(CancellationToken ct)
        {
            var windows = os == TargetOs.Windows;
            var f = new FakeHost(os, windows ? @"C:\Users\alice" : os == TargetOs.MacOS ? "/Users/alice" : "/home/alice") { VersionOutput = "GitHub Copilot CLI 1.0.73" };
            if (windows) f.File(@"C:\tools\copilot.exe", FakeHost.Pe).OnPath(@"C:\tools");
            else f.File(f.Home + "/.local/bin/copilot", os == TargetOs.MacOS ? FakeHost.MachO : FakeHost.Elf).OnPath("/usr/bin");
            var found = await new CopilotDetector().DetectAsync(f.Host(), ct);
            Assert.Equal((true, "1.0.73"), (found.Found, found.Version));
            return [on && !CopilotSignInSystems.IsOn(os) ? found with { SignIn = SignInCatalog.Copilot(reader) } : found];
        }
    }

    /// <summary>The person is signed in to Copilot there, unless <paramref name="signedIn"/> is false. Sets the core's reader: not async, so it stays set.</summary>
    private static Computer On(TargetOs os, bool signedIn = true, bool permitted = true)
    {
        const string alice = "https://github.com:alice";
        var keychain = new FakeMacKeychain();
        var keyring = new FakeSecretService();
        if (signedIn)
        {
            keychain.Add(alice, FakeSecrets.CopilotToken);
            if (permitted) keychain.Permit(alice);
            keyring.Add("/1", alice, FakeSecrets.CopilotToken);
        }
        ICopilotSignInReader reader = os switch
        {
            TargetOs.Windows => new WindowsCopilotSignInReader(new WindowsStore(signedIn ? FakeSecrets.CopilotToken : null)),
            TargetOs.MacOS => new MacCopilotSignInReader(keychain),
            _ => new LinuxCopilotSignInReader(keyring, "/home/alice/.copilot", _ => null),
        };
        SignInCatalog.CopilotReader = reader;
        return new Computer(os, on: true, reader);
    }

    /// <summary>The same computer, signed in, as the switch leaves it now.</summary>
    private static Computer AsItIs(TargetOs os)
    {
        On(os);
        return new Computer(os, on: false, SignInCatalog.CopilotReader);
    }

    // ------------------------------------------------------------------ each place

    private static async Task<AgentChoice> ReadinessAsync(ICliDetector clis) =>
        (await AgentReadiness.ChoicesAsync(clis, Ct)).Single(c => c.Cli == AgentClis.Copilot);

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

    /// <summary>Health's agents line, on a computer where Claude Code is ready too.</summary>
    private static async Task<(string Status, string Detail)> HealthAsync(ICliDetector clis)
    {
        var claude = TestClis.Found("claude", "/claude", [], []) with { SignIn = new CliSignIn(SignInStatus.SignedIn, "", [], new Dictionary<string, string>()) };
        var all = new FakeCliDetector([claude, .. await clis.DetectAllAsync(Ct)]);
        var check = await new DoctorService(new NoSystem(), null, all, null, null, null).CheckAgentsAsync(Ct);
        return (check.Status, check.Detail);
    }

    private static readonly TeamNeeds AdaNeedsCopilot = new() { Agents = [new() { Member = "Ada", Cli = "copilot" }] };

    private static DependencyProbe Probe(ICliDetector clis)
    {
        var found = clis.DetectAllAsync(Ct).GetAwaiter().GetResult();
        return new DependencyProbe(detectedCli: id => found.FirstOrDefault(c => c.CliId == id));
    }

    private static string? ImportCheck(ICliDetector clis) => TeamDependencyCheck.Run(AdaNeedsCopilot, Probe(clis)).Missing.SingleOrDefault()?.Fix;

    private static (string Fails, string Fix)? ReadyList(ICliDetector clis) =>
        TeamReadyChecklist.Items(AdaNeedsCopilot, Probe(clis), 0, envToSet: []).SingleOrDefault() is { } item ? (item.Fails, item.Fix) : null;

    /// <summary>
    /// What the Manager's tools answer: Copilot among every agent (no hire list), hiring a member on it, and then the row of a
    /// hire list with a Developer on Copilot.
    /// </summary>
    private static async Task<(string Offer, string Row, string Hired)> HireAsync(ICliDetector clis)
    {
        using var db = new TempDb();
        var done = new TaskCompletionSource<(string, string, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new ScriptedRunner();
        await using var bus = new BusEngine(db.OpenStore(), runner, new BusOptions { IdleOffer = false, AvailableAgents = ct => AgentReadiness.ChoicesAsync(clis, ct) });
        await bus.StartAsync(Ct);
        var team = await bus.CreateTeamAsync("Alpha", ct: Ct);
        static string DetailOf(JsonNode? rows, string key) => rows!.AsArray().Single(r => (string?)r![key] == "copilot")!["detail"]!.GetValue<string>();
        runner.On("Alpha/Manager", async (run, _) =>
        {
            try
            {
                var offer = DetailOf(JsonNode.Parse(await ToolAsync(run, "hiring", new JsonObject())), "cli");
                var hired = await ToolAsync(run, "hire", new JsonObject { ["name"] = "Developer Dana", ["cli"] = "copilot" });
                await bus.SetHireListAsync(team, [new HireListRow("Developer", "copilot", null)], Ct);
                done.TrySetResult((offer, DetailOf(JsonNode.Parse(await ToolAsync(run, "hiring", new JsonObject()))!["hireList"], "agent"), hired));
            }
            catch (Exception e) { done.TrySetException(e); }
            return RunResult.Ok;
        });
        await bus.PersonTellAsync("Alpha", "Manager", "build it", ct: Ct);
        return await done.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
    }

    private static async Task<string> ToolAsync(RunContext run, string tool, JsonObject args)
    {
        var call = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call", ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = args } };
        var reply = await new McpBusServer(run).HandleAsync(Encoding.UTF8.GetBytes(call.ToJsonString()), Ct);
        return JsonNode.Parse(reply.Json!)!["result"]!["content"]![0]!["text"]!.GetValue<string>();
    }

    // ------------------------------------------------------------------ runs

    private sealed class CopilotHeld : ICredentialModes
    {
        public CredentialMode? ModeFor(AgentCli cli) => AgentPresets.HostSignInMode(cli);
    }

    /// <summary>A launcher that finds Copilot with the sign-in detected on <paramref name="computer"/>.</summary>
    private static async Task<LaunchKit> KitAsync(Computer computer)
    {
        var kit = await LaunchKit.StartAsync(credentials: new CopilotHeld());
        ((FakeCliDetector)kit.Clis).Replace(TestClis.StandIn(kit.Root, kit.Host.Home, "copilot") with { SignIn = (await computer.DetectAllAsync(Ct)).Single().SignIn });
        await kit.Bus.AddMemberAsync("alpha", "mcopilot", "copilot", Ct);
        kit.Backend.Script = (_, p) => { p.Exit(0); return Task.CompletedTask; };
        return kit;
    }

    private static Task<LaunchOutcome> RunAsync(LaunchKit kit, RunKind kind) =>
        kit.Launcher.RunAsync(new LaunchRequest("alpha", "mcopilot", kind, "hi", null, PtySize.Default), Ct);

    /// <summary>
    /// A message to the Concierge with Copilot as its saved agent and no other agent here: the Concierge's defaults, and why the
    /// message was refused; null when the turn ran.
    /// </summary>
    private static async Task<(JsonNode Defaults, string? Refused)> ConciergeAsync(Computer computer, LaunchKit kit)
    {
        var service = new ConciergeService(new ConciergeStore(kit.Db.ConnectionString), kit.Bus, kit.Launcher.RunAsync, kit.Registry, new AppEvents(),
            (_, _, _) => Task.FromResult<JsonNode?>(null), _ => Task.FromResult("claude"), null)
        {
            AvailableAgents = ct => AgentReadiness.ChoicesAsync(computer, ct),
        };
        var defaults = (await service.DispatchAsync("concierge.setDefaults", new JsonObject { ["defaultAgent"] = "copilot" }, Ct))!;
        string id;
        try { id = (await service.DispatchAsync("concierge.send", new JsonObject { ["text"] = "hello" }, Ct))!["id"]!.GetValue<string>(); }
        catch (RpcException e) { return (defaults, e.Message); }
        await Wait.UntilAsync(async () => (await service.DispatchAsync("concierge.get", new JsonObject { ["id"] = id }, Ct))!["messages"]!.AsArray().Count == 2, "the answer");
        return (defaults, null);
    }

    // ------------------------------------------------------------------ switched on

    [Theory]
    [MemberData(nameof(Systems))]
    public async Task SignedIn_CopilotIsReadyInEveryPlace(TargetOs os)
    {
        var computer = On(os);
        const string ready = "installed (1.0.73) and signed in";
        Assert.Equal(new AgentChoice("copilot", true, ready), await ReadinessAsync(computer));
        Assert.Equal((DoctorStatus.Ok, "ready: claude, copilot"), await HealthAsync(computer));
        Assert.Null(ImportCheck(computer));
        Assert.Null(ReadyList(computer));
        var (offer, row, hired) = await HireAsync(computer);
        Assert.Equal((ready, ready), (offer, row));
        Assert.Contains("hired DeveloperDana (copilot) into team Alpha", hired);
    }

    [Theory]
    [MemberData(nameof(Systems))]
    public async Task NotSignedIn_EveryPlaceSaysToSignIn(TargetOs os)
    {
        var computer = On(os, signedIn: false);
        var choice = await ReadinessAsync(computer);
        Assert.False(choice.Ready);
        Assert.Contains("run 'copilot' in your own terminal and sign in with /login", choice.Detail);
        Assert.Equal((DoctorStatus.Warn, "ready: claude; installed, not signed in: copilot"), await HealthAsync(computer));
        Assert.Equal("sign in to the copilot CLI (Ada uses it)", ImportCheck(computer));
        Assert.Equal(("Ada cannot run: the copilot CLI is not signed in", "sign in to the copilot CLI"), ReadyList(computer));
        var (offer, row, _) = await HireAsync(computer);
        Assert.Equal((choice.Detail, choice.Detail), (offer, row));
    }

    [Theory]
    [MemberData(nameof(Systems))]
    public async Task ASignInGitHubRefuses_IsExpired_ForHiringAndTheConcierge(TargetOs os)
    {
        _gitHub = HttpStatusCode.Unauthorized;
        var computer = On(os);
        Assert.Equal(new AgentChoice("copilot", false, CopilotSignInCheck.Expired), await ReadinessAsync(computer));
        var (offer, row, _) = await HireAsync(computer);
        Assert.Equal((CopilotSignInCheck.Expired, CopilotSignInCheck.Expired), (offer, row));

        await using var kit = await KitAsync(computer);
        var (defaults, refused) = await ConciergeAsync(computer, kit);
        Assert.Equal((CopilotSignInCheck.Expired, CopilotSignInCheck.Expired), ((string?)defaults["fallbackReason"], refused));
        Assert.Empty(kit.Backend.Requests);
    }

    [Theory]
    [MemberData(nameof(Runs))]
    public async Task ARunOrTerminalSession_Starts_WithTheRunTokenOnly(TargetOs os, RunKind kind)
    {
        await using var kit = await KitAsync(On(os));
        var outcome = await RunAsync(kit, kind);
        Assert.Equal((RunEnd.Completed, null), (outcome.End, outcome.Reason));
        var request = Assert.Single(kit.Backend.Requests).Json;
        Assert.DoesNotContain(FakeSecrets.CopilotToken, request);
        var gateway = Assert.Single(kit.Gateways.Started);
        Assert.Equal(AgentPresets.CopilotPlaceholder(gateway.RunToken), LaunchKit.Env(JsonNode.Parse(request)!.AsObject())[AgentPresets.CopilotTokenVariable]);
    }

    [Theory]
    [MemberData(nameof(Runs))]
    public async Task ARunOrTerminalSession_WhoseSignInGitHubRefuses_StopsBeforeTheSandbox(TargetOs os, RunKind kind)
    {
        _gitHub = HttpStatusCode.Unauthorized;
        await using var kit = await KitAsync(On(os));
        var outcome = await RunAsync(kit, kind);
        Assert.Equal((RunEnd.StartFailed, CopilotSignInCheck.Expired), (outcome.End, outcome.Reason));
        Assert.Empty(kit.Backend.Requests);
    }

    [Theory]
    [MemberData(nameof(Systems))]
    public async Task TheConcierge_RunsOnCopilot(TargetOs os)
    {
        var computer = On(os);
        await using var kit = await KitAsync(computer);
        var (defaults, refused) = await ConciergeAsync(computer, kit);
        Assert.Equal(("copilot", null, null), ((string?)defaults["effectiveAgent"], (string?)defaults["fallbackReason"], refused));
        Assert.DoesNotContain(FakeSecrets.CopilotToken, Assert.Single(kit.Backend.Requests).Json);
    }

    [Fact]
    public async Task OnAMacWithoutPermission_EveryPlaceNamesTheButton_AndNoneSaysToSignIn()
    {
        var computer = On(TargetOs.MacOS, permitted: false);
        const string why = CopilotTokenRead.PermissionText;
        Assert.Equal(why[..^1] + " (Ada uses it)", ImportCheck(computer));
        Assert.Equal(("Ada cannot run: the copilot CLI's sign-in cannot be used here", why), ReadyList(computer));
        var (offer, row, _) = await HireAsync(computer);
        Assert.Equal((why, why), (offer, row));
        await using var kit = await KitAsync(computer);
        var (defaults, refused) = await ConciergeAsync(computer, kit);
        Assert.Equal((why, why), ((string?)defaults["fallbackReason"], refused));
        Assert.Empty(kit.Backend.Requests);
    }

    /// <summary>A keyring that cannot be used, and the reader's sentence for it.</summary>
    private static (FakeSecretService Keyring, string Why) KeyringProblem(string problem)
    {
        var signedIn = new FakeSecretService().Add("/1", "https://github.com:alice", FakeSecrets.CopilotToken, locked: problem == "locked");
        switch (problem)
        {
            case "locked": return (signedIn, LinuxCopilotSignInReader.LockedText);
            case "no keyring": signedIn.Fault = SecretServiceFault.NoService; return (signedIn, LinuxCopilotSignInReader.NoServiceText);
            case "no libsecret": signedIn.Fault = SecretServiceFault.NoLibrary; return (signedIn, LinuxCopilotSignInReader.NoLibraryText);
            case "silent": signedIn.Silent = true; return (signedIn, LinuxCopilotSignInReader.NoAnswerText);
            default: throw new ArgumentOutOfRangeException(nameof(problem));
        }
    }

    private static Computer OnLinux(FakeSecretService keyring)
    {
        var reader = new LinuxCopilotSignInReader(keyring, "/home/alice/.copilot", _ => null, TimeSpan.FromMilliseconds(200));
        SignInCatalog.CopilotReader = reader;
        return new Computer(TargetOs.Linux, on: true, reader);
    }

    [Theory]
    [InlineData("locked")]
    [InlineData("no keyring")]
    [InlineData("no libsecret")]
    [InlineData("silent")]
    public async Task OnLinuxWithAKeyringProblem_TheImportCheckTheReadyListAndHealth_GiveTheReadersSentence(string problem)
    {
        var (keyring, why) = KeyringProblem(problem);
        var computer = OnLinux(keyring);
        Assert.Equal(new AgentChoice("copilot", false, why), await ReadinessAsync(computer));
        Assert.Equal((DoctorStatus.Warn, "ready: claude; copilot: " + why[..^1]), await HealthAsync(computer));
        Assert.Equal(why[..^1] + " (Ada uses it)", ImportCheck(computer));
        Assert.Equal(("Ada cannot run: the copilot CLI's sign-in cannot be used here", why), ReadyList(computer));
    }

    [Theory]
    [InlineData("locked")]
    [InlineData("no keyring")]
    [InlineData("no libsecret")]
    [InlineData("silent")]
    public async Task OnLinuxWithAKeyringProblem_ThePickersAreToldOfTheStore(string problem)
    {
        var (keyring, why) = KeyringProblem(problem);
        var signIn = await DetectAnswerAsync(OnLinux(keyring));
        Assert.Equal(("not-signed-in", why, true), ((string?)signIn["status"], (string?)signIn["detail"], (bool?)signIn["storeProblem"]));
    }

    [Theory]
    [MemberData(nameof(Systems))]
    public async Task WithoutAKeyringProblem_TheAnswerSaysSo(TargetOs os)
    {
        Assert.False((bool?)(await DetectAnswerAsync(On(os)))["storeProblem"]);
        Assert.False((bool?)(await DetectAnswerAsync(On(os, signedIn: false)))["storeProblem"]);
    }

    [Theory]
    [InlineData("locked", RunKind.Headless)]
    [InlineData("no keyring", RunKind.Headless)]
    [InlineData("no libsecret", RunKind.Interactive)]
    [InlineData("silent", RunKind.Interactive)]
    public async Task ARunWithAKeyringProblem_IsRefusedWithTheReadersSentenceAlone(string problem, RunKind kind)
    {
        var (keyring, why) = KeyringProblem(problem);
        await using var kit = await KitAsync(OnLinux(keyring));
        var outcome = await RunAsync(kit, kind);
        Assert.Equal((RunEnd.StartFailed, why), (outcome.End, outcome.Reason));
        Assert.Empty(kit.Backend.Requests);
    }

    /// <summary>Copilot's signIn in agents.detect's answer, as the window gets it.</summary>
    private static async Task<JsonNode> DetectAnswerAsync(ICliDetector clis)
    {
        var dispatcher = new RpcDispatcher(new SandboxPlatformInfo(), () => [], agents: new GatewaySignInOverlay(clis, null));
        var answer = (await dispatcher.DispatchAsync("agents.detect", null, Ct))!.AsArray();
        return answer.Single(c => (string?)c!["cliId"] == AgentClis.Copilot)!["signIn"]!;
    }

    // ------------------------------------------------------------------ switched off

    [Fact]
    public async Task SwitchedOff_NoPlaceOffersCopilot_AndNoneSaysToSignIn()
    {
        foreach (var os in SystemsOff) await NoPlaceOffersCopilotAsync(os);
    }

    private static async Task NoPlaceOffersCopilotAsync(TargetOs os)
    {
        var computer = AsItIs(os);
        Assert.Equal(new AgentChoice("copilot", false, OffText), await ReadinessAsync(computer));
        // Named apart, never ready and never a warning.
        Assert.Equal((DoctorStatus.Ok, "ready: claude; cannot be used on this system yet: copilot"), await HealthAsync(computer));
        Assert.Equal(OffText[..^1] + " (Ada uses it)", ImportCheck(computer));
        Assert.Equal(("Ada cannot run: the copilot CLI's sign-in cannot be used here", OffText), ReadyList(computer));
        var (offer, row, _) = await HireAsync(computer);
        Assert.Equal((OffText, OffText), (offer, row));

        await using var kit = await KitAsync(computer);
        var (defaults, refused) = await ConciergeAsync(computer, kit);
        Assert.Equal((null, OffText, OffText), ((string?)defaults["effectiveAgent"], (string?)defaults["fallbackReason"], refused));
        Assert.Empty(kit.Backend.Requests);
    }

    [Theory]
    [InlineData(RunKind.Headless)]
    [InlineData(RunKind.Interactive)]
    public async Task SwitchedOff_ARunOrTerminalSession_IsRefusedBeforeTheSandbox(RunKind kind)
    {
        foreach (var os in SystemsOff)
        {
            await using var kit = await KitAsync(AsItIs(os));
            var outcome = await RunAsync(kit, kind);
            Assert.Equal((RunEnd.StartFailed, "copilot cannot run here yet: " + OffText), (outcome.End, outcome.Reason));
            Assert.Empty(kit.Backend.Requests);
        }
    }

    // ------------------------------------------------------------------ the Ready list, read again later

    [Fact]
    public async Task AReadyItem_FollowsTheSignIn_FromSwitchedOff_ToPermission_ToSignIn_ToDone()
    {
        using var db = new TempDb();
        await using var bus = new BusEngine(db.OpenStore(), new UnavailableRunner(), new BusOptions { IdleOffer = false });
        await bus.StartAsync(Ct);
        var team = await bus.CreateTeamAsync("Alpha", ct: Ct);
        await bus.AddMemberAsync(team, "Ada", "copilot", Ct);
        CliSignIn signIn = new(SignInStatus.Pending, OffText, [], new Dictionary<string, string>());
        var probe = new DependencyProbe(detectedCli: _ => TestClis.Found("copilot", "/c/copilot", [], []) with { SignIn = signIn });
        bus.ReadyChecklist.Probe = probe;
        bus.ReadyChecklist.Write(team, TeamReadyChecklist.Items(AdaNeedsCopilot, probe, team, envToSet: []));
        (string, string)? Now() => bus.ReadyChecklist.Read(team).SingleOrDefault() is { } i ? (i.Fails, i.Fix) : null;

        const string unusable = "Ada cannot run: the copilot CLI's sign-in cannot be used here";
        Assert.Equal((unusable, OffText), Now());
        signIn = signIn with { Status = SignInStatus.NotSignedIn, Detail = CopilotTokenRead.PermissionText, NeedsPermission = true };
        Assert.Equal((unusable, CopilotTokenRead.PermissionText), Now());
        signIn = signIn with { Detail = "Not signed in", NeedsPermission = false };
        Assert.Equal(("Ada cannot run: the copilot CLI is not signed in", "sign in to the copilot CLI"), Now());
        signIn = signIn with { Status = SignInStatus.SignedIn };
        Assert.Null(Now());
    }

    [Theory]
    [InlineData("locked")]
    [InlineData("no keyring")]
    [InlineData("no libsecret")]
    [InlineData("silent")]
    public async Task AReadyItemOfAKeyringProblem_ChangesBackOnceTheKeyringIsOpen(string problem)
    {
        using var db = new TempDb();
        await using var bus = new BusEngine(db.OpenStore(), new UnavailableRunner(), new BusOptions { IdleOffer = false });
        await bus.StartAsync(Ct);
        var team = await bus.CreateTeamAsync("Alpha", ct: Ct);
        await bus.AddMemberAsync(team, "Ada", "copilot", Ct);
        var (keyring, why) = KeyringProblem(problem);
        (string, string)? Now(FakeSecretService on)
        {
            bus.ReadyChecklist.Probe = Probe(OnLinux(on));
            return bus.ReadyChecklist.Read(team).SingleOrDefault() is { } i ? (i.Fails, i.Fix) : null;
        }

        bus.ReadyChecklist.Write(team, TeamReadyChecklist.Items(AdaNeedsCopilot, Probe(OnLinux(keyring)), team, envToSet: []));
        Assert.Equal(("Ada cannot run: the copilot CLI's sign-in cannot be used here", why), Now(keyring));
        // Open, with no sign-in of Copilot in it: now signing in is what helps.
        Assert.Equal(("Ada cannot run: the copilot CLI is not signed in", "sign in to the copilot CLI"), Now(new FakeSecretService()));
        // Closed again, and open with the sign-in in it.
        Assert.Equal(("Ada cannot run: the copilot CLI's sign-in cannot be used here", why), Now(keyring));
        Assert.Null(Now(new FakeSecretService().Add("/1", "https://github.com:alice", FakeSecrets.CopilotToken)));
    }
}
