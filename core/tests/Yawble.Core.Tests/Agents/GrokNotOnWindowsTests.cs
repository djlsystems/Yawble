using System.Text.Json.Nodes;
using Yawble.Core.Agents;
using Yawble.Core.Agents.Profiles;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Provenance;
using Yawble.Core.Sandboxing;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Launch;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Agents;

/// <summary>
/// The "Grok (unified)" agent does not run on Windows: with grok 2.x, 1.0.x, an unknown version or no grok it gives one
/// reason everywhere (detection, hiring, a run, Test, sign-in, install, update). On macOS and Linux nothing changes.
/// Fakes only: a scripted 'grok --version', no grok, no network.
/// </summary>
public class GrokNotOnWindowsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Reason = "Grok 2.x cannot run in the Windows sandbox yet, so Grok (unified) does not work on Windows. "
        + "A computer with Grok 1.0.x uses the 'Grok Build (xAI)' agent.";

    private const string Unknown = "not grok at all";

    /// <summary>A computer with that --version output; null: no grok.</summary>
    private static FakeHost Computer(TargetOs os, string? version)
    {
        if (os == TargetOs.Windows)
        {
            var w = new FakeHost(os, @"C:\Users\u").File(@"C:\Users\u\.grok\auth.json", SignInTests.GrokAuthJson);
            w.Vars["LOCALAPPDATA"] = @"C:\Users\u\AppData\Local";
            if (version is null) return w;
            w.File(@"C:\Users\u\.grok\bin\grok.exe", FakeHost.Pe).OnPath(@"C:\Users\u\.grok\bin");
            w.VersionOutput = version;
            return w;
        }
        var home = os == TargetOs.MacOS ? "/Users/u" : "/home/u";
        var f = new FakeHost(os, home).File(home + "/.grok/auth.json", SignInTests.GrokAuthJson);
        if (version is null) return f;
        f.File(home + "/.grok/downloads/grok-x", FakeHost.Elf).Link(home + "/.grok/bin/grok", "../downloads/grok-x").OnPath(home + "/.grok/bin", "/usr/bin");
        f.VersionOutput = version;
        return f;
    }

    private static Task<DetectedCli> Unified(TargetOs os, string? version) => new GrokUnifiedDetector().DetectAsync(Computer(os, version).Host(), Ct);

    public static TheoryData<string?> Installs => new() { GrokUnifiedTests.UnifiedVersion, GrokUnifiedTests.LegacyVersion, Unknown, (string?)null };

    [Theory]
    [MemberData(nameof(Installs))]
    public async Task OnWindows_EveryInstallAndNone_GivesTheOneReason_AndNoSignInCommand(string? version)
    {
        GrokSignIn.SignInAvailable = true; // no command on Windows even with the app's sign-in on
        var cli = await Unified(TargetOs.Windows, version);

        Assert.True(cli.NotOnThisSystem);
        Assert.Equal(version is not null, cli.Found);
        Assert.Equal(version is null ? null : Reason, cli.WrongAgent);
        Assert.Equal(version is null ? 0 : 1, cli.Problems.Count(p => p == Reason));
        Assert.Equal(Reason, cli.InstallHelp);
        Assert.Null(cli.SignIn!.SignInCommand);
        Assert.Equal(version == GrokUnifiedTests.UnifiedVersion ? GrokDetector.Unified : version == GrokUnifiedTests.LegacyVersion ? GrokDetector.Legacy : null, cli.Variant);
        Assert.Equal(new AgentChoice(AgentClis.GrokUnified, false, Reason), AgentReadiness.Of(AgentClis.GrokUnified, cli));
    }

    [Theory]
    [InlineData(TargetOs.Linux)]
    [InlineData(TargetOs.MacOS)]
    public async Task OffWindows_TheWordsAreTheOldOnes(TargetOs os)
    {
        var two = await Unified(os, GrokUnifiedTests.UnifiedVersion);
        Assert.Null(two.WrongAgent);
        Assert.True(AgentReadiness.Of(AgentClis.GrokUnified, two).Ready);

        var one = await Unified(os, GrokUnifiedTests.LegacyVersion);
        Assert.Equal("grok 1.0.100 is installed; Grok (unified) needs Grok 2.x. Set the team or member to the 'Grok' agent, which runs 1.0.x.", one.WrongAgent);

        var unknown = await Unified(os, Unknown);
        Assert.Null(unknown.WrongAgent);

        var none = await Unified(os, null);
        Assert.StartsWith("Install xAI's Grok CLI 2.x (the unified CLI) yourself.", none.InstallHelp);
        Assert.Equal("not installed on this computer", AgentReadiness.Of(AgentClis.GrokUnified, none).Detail);

        Assert.All(new[] { two, one, unknown, none }, c => Assert.False(c.NotOnThisSystem));

        var grok = await new GrokDetector().DetectAsync(Computer(os, GrokUnifiedTests.UnifiedVersion).Host(), Ct);
        Assert.Equal("The Grok CLI on this computer is 2.0.9, the unified CLI (grok 2.x). The 'Grok' agent needs Grok 1.0.x. "
            + "The 'Grok (unified)' agent is the agent for Grok 2.x and works only if this computer already has a Grok (xAI) sign-in.", grok.WrongAgent);
        Assert.DoesNotContain("GROK_VERSION", new GrokDetector().InstallHelp(os));
    }

    [Fact]
    public async Task OnWindows_TheGrokAgentWith2xInstalled_AsksFor1x_AndSaysHowToInstallIt()
    {
        var grok = await new GrokDetector().DetectAsync(Computer(TargetOs.Windows, GrokUnifiedTests.UnifiedVersion).Host(), Ct);
        Assert.Equal("The Grok CLI on this computer is 2.0.9, the unified CLI (grok 2.x). The 'Grok Build (xAI)' agent needs Grok 1.0.x, the version that works on Windows. "
            + "To install it, in PowerShell: $env:GROK_VERSION='1.0.112'; irm https://x.ai/cli/install.ps1 | iex", grok.WrongAgent);
        Assert.DoesNotContain("unified)", grok.WrongAgent);
        Assert.False(grok.NotOnThisSystem);

        var legacy = await new GrokDetector().DetectAsync(Computer(TargetOs.Windows, GrokUnifiedTests.LegacyVersion).Host(), Ct);
        Assert.Null(legacy.WrongAgent);
        Assert.True(AgentReadiness.Of(AgentClis.Grok, legacy).Ready);

        var help = new GrokDetector().InstallHelp(TargetOs.Windows);
        Assert.Contains(GrokDetector.WindowsInstall, help);
        Assert.Contains("needs Grok 1.0.x, the version that works on Windows", help);
    }

    [Fact]
    public async Task NoOtherAgentIsNotOnThisSystem()
    {
        var h = Computer(TargetOs.Windows, GrokUnifiedTests.LegacyVersion).Host();
        foreach (var d in CliDetectorRegistry.Default)
            Assert.Equal(d.CliId == AgentClis.GrokUnified, (await d.DetectAsync(h, Ct)).NotOnThisSystem);
    }

    [Fact]
    public async Task AgentsDetect_CarriesTheField()
    {
        var clis = new FakeCliDetector(await Unified(TargetOs.Windows, null), await Unified(TargetOs.Linux, null));
        var dispatcher = new RpcDispatcher(new Yawble.Core.Sandboxing.SandboxPlatformInfo(), () => [], agents: clis);
        // The not-offered agent is not in agents.detect, but agents.notOffered with detect: true carries its detection.
        var offered = (await dispatcher.DispatchAsync("agents.detect", null, Ct))!.AsArray();
        Assert.Empty(offered);
        var answer = (await dispatcher.DispatchAsync("agents.notOffered", new() { ["detect"] = true }, Ct))!.AsArray();
        var detected = answer[0]!["detected"]!.AsObject();
        Assert.Equal("grok-unified", detected["cliId"]!.GetValue<string>());
        Assert.True(detected["notOnThisSystem"]!.GetValue<bool>());
        Assert.False(detected.ContainsKey("notOnThisSystemReason"));
    }

    // ================================================================ what is refused

    [Theory]
    [MemberData(nameof(Installs))]
    public async Task ARun_IsRefusedBeforeItStarts_ForTheAgentAndACustomAgentOnIt(string? version)
    {
        await using var kit = await LaunchKit.StartAsync(clis: new FakeCliDetector(await Unified(TargetOs.Windows, version)));
        foreach (var subject in new[]
                 {
                     new LaunchMember(0, AgentTestSessions.Team, "grok-unified", AgentCli.GrokUnified),
                     new LaunchMember(0, AgentTestSessions.Team, "grok-unified", AgentCli.GrokUnified, Agent: "Mine", Custom: new ArgvCustomization([], ["--x"], [])),
                 })
        {
            var outcome = await kit.Launcher.RunAsync(
                new LaunchRequest(AgentTestSessions.Team, "grok-unified", RunKind.Interactive, null, null, PtySize.Default, Subject: subject), Ct);
            Assert.Equal(RunEnd.StartFailed, outcome.End);
            Assert.Contains("This member's agent is 'Grok (unified)'. " + Reason, outcome.Reason);
            Assert.DoesNotContain("not installed", outcome.Reason);
        }
        Assert.Empty(kit.Backend.Requests);
    }

    [Theory]
    [MemberData(nameof(Installs))]
    public async Task AgentsTest_IsRefused_ForTheAgentAndACustomAgentOnIt(string? version)
    {
        using var db = new TempDb();
        AgentProfileStore? store = null;
        store = new AgentProfileStore(db.ConnectionString, new AgentChangeLog(db.ConnectionString, null, (a, m) => store!.ResolveModel(a, m)), new SqliteAgentUsage(db.ConnectionString));
        store.Duplicate(AgentCli.GrokUnified, "Mine");
        var hub = new TerminalHub(new AppEvents());
        var tests = new AgentTestSessions(null, "no launcher", hub, new FakeCliDetector(await Unified(TargetOs.Windows, version)), agents: store);
        foreach (var agent in new[] { null, "Mine" })
        {
            var e = await Assert.ThrowsAsync<RpcException>(() => tests.StartAsync("grok-unified", agent, diagnostic: true, Ct));
            Assert.Equal(("unavailable", Reason), (e.Code, e.Message));
        }
        Assert.False(hub.IsLive(AgentTestSessions.Channel("grok-unified")));
    }

    private sealed class CountingTerminal : IUpdateTerminal
    {
        public int Opened { get; private set; }

        public void Open(string title, IReadOnlyList<string> command) => Opened++;
    }

    [Theory]
    [MemberData(nameof(Installs))]
    public async Task SignInInstallAndUpdate_AreRefused_WithTheReason_AndOpenNothing(string? version)
    {
        await using var kit = await LaunchKit.StartAsync();
        var terminal = new CountingTerminal();
        var started = 0;
        var rpc = new AgentInfoRpc(kit.Launcher, kit.Defaults, new ModelCatalog(), new FakeCliDetector(await Unified(TargetOs.Windows, version)), kit.Records,
            new SqliteMemberDirectory(kit.Db.ConnectionString), terminal)
        { StartTerminal = _ => started++ };
        foreach (var signInOn in new[] { false, true })
        {
            GrokSignIn.SignInAvailable = signInOn;
            foreach (var method in new[] { "agents.signIn", "agents.install", "agents.checkForUpdates" })
                using (Actor.Use(Actor.Window))
                {
                    var e = await Assert.ThrowsAsync<RpcException>(() => rpc.DispatchAsync(method, new JsonObject { ["cli"] = "grok-unified" }, Ct));
                    Assert.Equal((method, "unavailable", Reason), (method, e.Code, e.Message));
                }
        }
        Assert.Equal((0, 0), (terminal.Opened, started));
    }
}
