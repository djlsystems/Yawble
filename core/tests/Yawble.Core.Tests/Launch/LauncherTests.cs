using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Launch;
using Yawble.Core.Sandboxing;
using Yawble.Core.Policy;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Agents;
using Yawble.Core.Tests.Agents;
using Xunit;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// The whole launcher over a real bus and database, with the gateway and the credential modes faked and a
/// scripted backend in place of the sandbox. Time runs 60x faster, so the policy's 60 s floors are 1 s here.
/// </summary>
internal sealed class LaunchKit : IAsyncDisposable
{
    public const double Speed = 60;

    private LaunchKit(TempDb db, string root, BusEngine bus, SandboxLauncher launcher, ScriptedBackend backend,
        FakeGatewayFactory gateways, RunRecordStore records, LaunchHost host)
    {
        Db = db;
        Root = root;
        Bus = bus;
        Launcher = launcher;
        Backend = backend;
        Gateways = gateways;
        Records = records;
        Host = host;
        Sessions = new InteractiveSessions(bus, launcher);
    }

    public TempDb Db { get; }
    public string Root { get; }
    public BusEngine Bus { get; }
    public SandboxLauncher Launcher { get; }
    public ScriptedBackend Backend { get; }
    public FakeGatewayFactory Gateways { get; }
    public RunRecordStore Records { get; }
    public LaunchHost Host { get; }
    public InteractiveSessions Sessions { get; }
    public AgentDefaultsStore Defaults { get; private init; } = null!;
    public RunRegistry Registry => Launcher.Registry;

    private bool _ownsDb = true;

    /// <param name="db">A database another fixture owns (the gateway fixture): not disposed by the kit.</param>
    /// <param name="gateways">The real gateway factory; the fake when null (then <see cref="Gateways"/> is it).</param>
    public static async Task<LaunchKit> StartAsync(int limit = 4, int idleSec = 60, int wallSec = 120, ICredentialModes? credentials = null,
        TempDb? db = null, IRunGatewayFactory? gateways = null, IRunTranscripts? transcripts = null, ISandboxBackend? realBackend = null,
        double speed = Speed, IReadOnlyList<string>? allowHosts = null, Func<IAgentRunner, LaunchHost, string, IAgentRunner>? wrapRunner = null,
        ICliDetector? clis = null, Func<string, string?>? realPath = null, Func<int, RunTree?>? runTrees = null,
        Yawble.Core.Agents.ICliModelSettings? cliSettings = null, Func<string, LaunchHost, LaunchHost>? hostWith = null,
        Action<string>? log = null, int? diskMb = null, IDiskMeasurer? diskMeasurer = null,
        TimeProvider? timeProvider = null)
    {
        var ownsDb = db is null;
        db ??= new TempDb();
        // Canonical from the start, so the kit's own paths are the ones the launcher compiles (a symlinked temp root).
        var root = HostPathCanonicalizer.Canonicalize(Path.Combine(db.Dir, "machine"));
        var clock = timeProvider ?? new ScaledTimeProvider(speed);
        // The agent CLIs are stand-ins "installed on the host" outside the home and the app root (<root>/host-clis/<cli>/).
        Directory.CreateDirectory(Path.Combine(root, "home"));
        clis ??= TestClis.StandIns(root, Path.Combine(root, "home"));
        var host = new LaunchHost(TargetOsExtensions.Host, Path.Combine(root, "home"), Path.Combine(root, "app"), Path.Combine(root, "install"),
            clis, HostPathCanonicalizer.Canonicalize, RealPath: realPath);
        // A test's own host facts (the host tools), given the kit's root.
        if (hostWith is not null) host = hostWith(root, host);
        // As LaunchWiring wires the real core: canonical paths, so a symlinked temp root (macOS /var) behaves as in the app.
        var policies = new PolicyStore(db.ConnectionString, canonicalize: HostPathCanonicalizer.Canonicalize);
        policies.SaveGlobal(GlobalPolicy.Default with
        {
            Network = new NetworkPolicy(allowHosts ?? []),
            Compute = new ComputePolicy(idleSec, wallSec, DiskMb: diskMb),
            App = new AppPolicy(limit, "default"),
        });
        var backend = new ScriptedBackend();
        var fakeGateways = new FakeGatewayFactory();
        var records = new RunRecordStore(db.ConnectionString);
        var defaults = new AgentDefaultsStore(db.ConnectionString);
        var launcher = new SandboxLauncher(host, new SqliteMemberDirectory(db.ConnectionString), policies,
            credentials ?? new FakeCredentialModes(), gateways ?? fakeGateways, realBackend ?? backend, records, new RunRegistry(), clock,
            transcripts: transcripts, agentDefaults: defaults,
            // The scripted backend's pids are not real processes: never the real macOS process table behind them (a real
            // backend keeps the launcher's own default).
            runTrees: runTrees ?? (realBackend is null ? _ => null : null), cliSettings: cliSettings, log: log, diskMeasurer: diskMeasurer);
        // The app wraps the launcher's runner (TeamRepoRunner: the member's clone of the team repository).
        IAgentRunner runner = new SandboxAgentRunner(launcher);
        if (wrapRunner is not null) runner = wrapRunner(runner, host, db.ConnectionString);
        var bus = new BusEngine(new BusStore(db.ConnectionString), runner,
            new BusOptions { MaxConcurrentAgents = () => limit, SafetyPoll = TimeSpan.FromMilliseconds(50) });
        await bus.StartAsync();
        await bus.CreateTeamAsync("alpha");
        await bus.AddMemberAsync("alpha", "dev1", "claude");
        await bus.AddMemberAsync("alpha", "dev2", "grok");
        return new LaunchKit(db, root, bus, launcher, backend, fakeGateways, records, host) { _ownsDb = ownsDb, Defaults = defaults };
    }

    public IReadOnlyList<Message> Messages()
    {
        using var store = Db.OpenStore();
        return store.AllMessages();
    }

    public Message Outcome(string member) =>
        Messages().Last(m => m.Source == "alpha/" + member && m.Type is MessageTypes.Completed or MessageTypes.Failed);

    public async Task<Message> OutcomeAsync(string member)
    {
        await Wait.UntilAsync(() => Messages().Any(m => m.Source == "alpha/" + member && m.Type is MessageTypes.Completed or MessageTypes.Failed),
            $"{member}'s run to end");
        return Outcome(member);
    }

    public RunLayout Layout(string member, AgentCli cli) =>
        RunLayout.Standard(Host.Os, Host.Home, Host.AppDataRoot, Host.InstallDir,
            new Yawble.Core.Policy.MemberRef("alpha", member), cli, Launcher.DetectCliAsync(cli, false, CancellationToken.None).GetAwaiter().GetResult(), []);

    /// <summary>The kit's detector (stand-ins unless the test passed its own).</summary>
    public ICliDetector Clis => Host.Clis;

    /// <summary>
    /// Whether a compiled request is <paramref name="member"/>'s: its cwd (the member's clone) has the path
    /// segments members/&lt;member&gt;, with either separator (Windows requests use backslashes).
    /// </summary>
    public static bool IsFor(string requestJson, string member)
    {
        var cwd = JsonNode.Parse(requestJson)!["process"]!["cwd"]!.GetValue<string>();
        var parts = cwd.Split('/', '\\');
        for (var i = 0; i + 1 < parts.Length; i++)
            if (parts[i] == "members" && string.Equals(parts[i + 1], member, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public static Dictionary<string, string> Env(JsonObject request) =>
        request["process"]!["env"]!.AsArray().Select(e => e!.GetValue<string>())
            .ToDictionary(e => e[..e.IndexOf('=')], e => e[(e.IndexOf('=') + 1)..]);

    public async ValueTask DisposeAsync()
    {
        await Bus.DisposeAsync();
        if (_ownsDb) Db.Dispose();
    }
}

public class LauncherTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonElement Run(Message m) => JsonDocument.Parse(m.Payload).RootElement.GetProperty("run");

    /// <summary>macOS: the run's own temp folder exists while the run runs and is gone after, however it ended.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task AMacRunsTempFolderLivesExactlyAsLongAsTheRun(int exitCode)
    {
        if (!OperatingSystem.IsMacOS()) Assert.Skip("macOS: the per-user temp folder");
        await using var kit = await LaunchKit.StartAsync();
        string? tmpdir = null;
        var existed = false;
        kit.Backend.Script = (req, p) =>
        {
            if (LaunchKit.IsFor(req.ToJsonString(), "dev1"))
            {
                tmpdir = LaunchKit.Env(req)["TMPDIR"];
                existed = Directory.Exists(tmpdir) && !Directory.EnumerateFileSystemEntries(tmpdir).Any();
                File.WriteAllText(Path.Combine(tmpdir, "CoreFxPipe_left"), "");
            }
            p.Exit(exitCode);
            return Task.CompletedTask;
        };
        await kit.Bus.PersonTellAsync("alpha", "dev1", "build it", ct: Ct);
        await kit.OutcomeAsync("dev1");
        Assert.NotNull(tmpdir);
        Assert.Matches("/yr-[0-9a-f]{8}$", tmpdir);
        Assert.True(existed, "made, empty, before the run");
        Assert.False(Directory.Exists(tmpdir), "removed when the run ended");
    }

    [Fact]
    public async Task APromptTooLongForACommandLine_IsWrittenToAFileInTheMembersHome_AndTheCliIsToldToReadIt()
    {
        await using var kit = await LaunchKit.StartAsync();
        JsonObject? seen = null;
        var layout = kit.Layout("dev1", AgentCli.Claude);
        kit.Backend.Script = (req, p) =>
        {
            if (LaunchKit.IsFor(req.ToJsonString(), "dev1")) seen = req;
            p.Exit(0);
            return Task.CompletedTask;
        };
        var instruction = "Build the parser. " + string.Join(" ", Enumerable.Range(1, 4_000).Select(i => $"step{i:D4}\"x\""));
        Assert.True(instruction.Length > 40_000);
        await kit.Bus.PersonTellAsync("alpha", "dev1", instruction, ct: Ct);
        Assert.Equal(MessageTypes.Completed, (await kit.OutcomeAsync("dev1")).Type);

        var commandLine = seen!["process"]!["commandLine"]!.GetValue<string>();
        Assert.True(commandLine.Length < 32_767, $"{commandLine.Length:N0} characters");
        var file = LongPrompt.FilePath(layout);
        Assert.Contains("too long for a command line", commandLine);
        Assert.Contains(file, commandLine.Replace("\\\\", "\\"));
        Assert.DoesNotContain("step4000", commandLine);
        var written = await File.ReadAllTextAsync(file, Ct);
        Assert.Contains(instruction, written);

        // A short one goes on the command line as before.
        Assert.False(LongPrompt.TooLong("write hello.txt"));
        Assert.Equal("write hello.txt", LongPrompt.Place(layout, "write hello.txt"));
    }

    [Fact]
    public async Task AClaudeMemberRunsHeadlessWithOnlyThePlaceholderAndTheSeed()
    {
        await using var kit = await LaunchKit.StartAsync();
        JsonObject? seen = null;
        string? claudeJson = null, settingsJson = null;
        var layout = kit.Layout("dev1", AgentCli.Claude);
        kit.Backend.Script = async (req, p) =>
        {
            if (LaunchKit.Env(req).GetValueOrDefault("CLAUDE_CONFIG_DIR") is { } dir && dir.Contains("dev1"))
            {
                seen = req;
                claudeJson = await File.ReadAllTextAsync(Path.Combine(dir, ".claude.json"));
                settingsJson = await File.ReadAllTextAsync(Path.Combine(dir, "settings.json"));
            }
            p.Exit(0);
        };
        await kit.Bus.PersonTellAsync("alpha", "dev1", "write hello.txt", ct: Ct);
        var outcome = await kit.OutcomeAsync("dev1");

        Assert.Equal(MessageTypes.Completed, outcome.Type);
        Assert.Equal("completed", Run(outcome).GetProperty("end").GetString());
        Assert.NotNull(seen);
        var env = LaunchKit.Env(seen!);
        var gateway = kit.Gateways.Started.Single(g => g.Run.Member == "dev1");
        // The sandbox's only credential is the run token, which is also its bus identity.
        Assert.Equal(gateway.RunToken, env["CLAUDE_CODE_OAUTH_TOKEN"]);
        Assert.Equal(gateway.RunToken, env["YAWBLE_RUN_TOKEN"]);
        // The proxy URL carries the run token as its password where the sandbox takes it (not on Linux).
        Assert.Equal(SandboxRequestCompiler.NetworkProxy(TargetOsExtensions.Host, gateway.Port, gateway.RunToken), seen!["runtimeConfig"]!["networkProxy"]!.GetValue<string>());
        // The sandbox's own timeout is the run's bound (four times the 120 s limit), the gateway token's life that plus 5 min.
        Assert.Equal(480_000, seen["process"]!["timeout"]!.GetValue<long>());
        Assert.Equal(TimeSpan.FromSeconds(480) + TimeSpan.FromMinutes(5), gateway.Run.TokenLifetime);
        Assert.Equal("1", env["CLAUDE_CODE_DISABLE_OFFICIAL_MARKETPLACE_AUTOINSTALL"]);
        Assert.Equal("1", env["DISABLE_AUTOUPDATER"]);
        Assert.Equal("1", env["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"]);
        Assert.Contains("write hello.txt", seen["process"]!["commandLine"]!.GetValue<string>());
        Assert.NotNull(gateway.Plan);
        Assert.True(gateway.Disposed);

        // Claude's config seed, on disk: 4 keys, the clone trusted.
        var state = JsonNode.Parse(claudeJson!)!;
        Assert.True(state["hasCompletedOnboarding"]!.GetValue<bool>());
        Assert.True(state["hasSeenAutoDefaultNudge"]!.GetValue<bool>());
        Assert.True(state["projects"]![AgentPresets.ClaudeProjectKey(layout)]!["hasTrustDialogAccepted"]!.GetValue<bool>());
        var settings = JsonNode.Parse(settingsJson!)!;
        Assert.True(settings["skipDangerousModePermissionPrompt"]!.GetValue<bool>());
        // No AI attribution in the agent's commits or pull requests.
        Assert.Equal("", settings["attribution"]!["commit"]!.GetValue<string>());
        Assert.Equal("", settings["attribution"]!["pr"]!.GetValue<string>());
        Assert.False(settings["includeCoAuthoredBy"]!.GetValue<bool>());
        Assert.DoesNotContain(gateway.RunToken, claudeJson);

        var record = kit.Records.All().Single(r => r.Member == "dev1");
        Assert.Equal("completed", record.EndClass);
        Assert.Equal(0, record.ExitCode);
        Assert.Equal("headless", record.Kind);
        Assert.Contains(record.RunKey, outcome.Payload);
        Assert.NotNull(record.SandboxPid);
        Assert.Equal(JsonDocument.Parse(outcome.Payload).RootElement.GetProperty("runId").GetInt64(), record.BusRunId);
    }

    [Fact]
    public async Task AGrokRunThatExitsZeroOnARevokedCredentialIsReportedFromTheGateway()
    {
        await using var kit = await LaunchKit.StartAsync();
        kit.Gateways.RejectCredential = true;
        kit.Backend.Script = (_, p) => { p.Exit(0); return Task.CompletedTask; };
        await kit.Bus.PersonTellAsync("alpha", "dev2", "anything", ct: Ct);
        var outcome = await kit.OutcomeAsync("dev2");
        Assert.Equal(MessageTypes.Failed, outcome.Type);
        Assert.Equal(FailureClasses.Credential, Payload.Field(outcome, "failureClass"));
        Assert.Equal(GatewayVerdict.CredentialReason, Payload.Field(outcome, "reason"));
        Assert.Equal(0, Run(outcome).GetProperty("exitCode").GetInt32());
    }

    [Fact]
    public async Task GrokPlaceholderOnlyAuthJsonIsCleanAndARealOneIsDeleted()
    {
        await using var kit = await LaunchKit.StartAsync();
        var grokHome = AgentPresets.GrokHome(kit.Layout("dev2", AgentCli.Grok));
        var real = false;
        kit.Backend.Script = async (req, p) =>
        {
            var env = LaunchKit.Env(req);
            if (env.ContainsKey("GROK_HOME"))
            {
                // grok 1.0.70 in login mode writes exactly this; the second run plants a "real" login.
                var token = env["YAWBLE_RUN_TOKEN"];
                var json = real
                    ? """{"key":"fake-real-session-not-a-credential","auth_mode":"oauth","refresh_token":"fake"}"""
                    : $$"""{"key":"{{token}}","auth_mode":"external"}""";
                await File.WriteAllTextAsync(Path.Combine(env["GROK_HOME"], "auth.json"), json);
            }
            p.Exit(0);
        };
        await kit.Bus.PersonTellAsync("alpha", "dev2", "first", ct: Ct);
        var first = await kit.OutcomeAsync("dev2");
        Assert.Equal(MessageTypes.Completed, first.Type);
        Assert.Equal(0, Run(first).GetProperty("guardrails").GetArrayLength());
        Assert.True(File.Exists(Path.Combine(grokHome, "auth.json")));

        real = true;
        await Wait.UntilAsync(() => kit.Bus.IsQuiescentAsync(Ct), "quiet");
        await kit.Bus.PersonTellAsync("alpha", "dev2", "second", ct: Ct);
        await Wait.UntilAsync(() => kit.Messages().Count(m => m.Source == "alpha/dev2" && m.Type == MessageTypes.Completed) == 2, "second run");
        var second = kit.Outcome("dev2");
        var g = Run(second).GetProperty("guardrails");
        Assert.Equal(1, g.GetArrayLength());
        Assert.Equal(PostRunChecks.GrokAuthFile, g[0].GetProperty("kind").GetString());
        Assert.Equal("deleted", g[0].GetProperty("action").GetString());
        Assert.False(File.Exists(Path.Combine(grokHome, "auth.json")));
    }

    [Fact]
    public async Task AClaudeCredentialsFileFromALoginIsDeletedAndRecorded()
    {
        await using var kit = await LaunchKit.StartAsync();
        kit.Backend.Script = async (req, p) =>
        {
            if (LaunchKit.Env(req).GetValueOrDefault("CLAUDE_CONFIG_DIR") is { } dir && dir.Contains("dev1"))
                await File.WriteAllTextAsync(Path.Combine(dir, ".credentials.json"), """{"claudeAiOauth":{"accessToken":"fake"}}""");
            p.Exit(0);
        };
        await kit.Bus.PersonTellAsync("alpha", "dev1", "type /login", ct: Ct);
        var outcome = await kit.OutcomeAsync("dev1");
        var g = Run(outcome).GetProperty("guardrails");
        Assert.Equal(PostRunChecks.ClaudeCredentialsFile, g[0].GetProperty("kind").GetString());
        Assert.False(File.Exists(Path.Combine(AgentPresets.ClaudeConfigDir(kit.Layout("dev1", AgentCli.Claude)), ".credentials.json")));
        Assert.Contains(PostRunChecks.ClaudeCredentialsFile, kit.Records.All().Single(r => r.Member == "dev1").Guardrails);
    }

    [Fact]
    public async Task ARunPastItsWallClockLimitEndsWithTimeoutAndFreesItsSlot()
    {
        await using var kit = await LaunchKit.StartAsync(limit: 1, idleSec: 3600, wallSec: 60);
        kit.Backend.Script = (req, p) =>
        {
            if (!LaunchKit.Env(req).GetValueOrDefault("CLAUDE_CONFIG_DIR", "").Contains("dev1")) p.Exit(0);
            return Task.CompletedTask; // dev1 loops forever
        };
        await kit.Bus.PersonTellAsync("alpha", "dev1", "loop forever", ct: Ct);
        var outcome = await kit.OutcomeAsync("dev1");
        Assert.Equal(FailureClasses.Timeout, Payload.Field(outcome, "failureClass"));
        Assert.StartsWith("timeout", Payload.Field(outcome, "reason"));
        Assert.True(Run(outcome).GetProperty("killLatencyMs").GetInt64() < 5000);
        Assert.Equal(1, kit.Backend.Spawned[0].TimeoutKillCalls);
        var record = kit.Records.All().First(r => r.Member == "dev1");
        Assert.Equal("timeout", record.EndClass);
        Assert.False(record.TreeSurvived);
        // The slot is free again: the Manager (woken by agent.failed) gets to run.
        await Wait.UntilAsync(() => kit.Records.All().Any(r => r.Member == "Manager" && r.EndClass == "completed"), "the Manager's run");
    }

    [Fact]
    public async Task ARunThatStopsCallingProgressEndsWithIdle()
    {
        await using var kit = await LaunchKit.StartAsync(idleSec: 60, wallSec: 3600);
        kit.Backend.Script = (_, _) => Task.CompletedTask; // never exits, never calls progress
        await kit.Bus.PersonTellAsync("alpha", "dev2", "go quiet", ct: Ct);
        var outcome = await kit.OutcomeAsync("dev2");
        Assert.Equal(FailureClasses.Idle, Payload.Field(outcome, "failureClass"));
        Assert.Matches(@"^idle: no progress for 60 s; last seen: the run's start at \d{4}-\d\d-\d\d \d\d:\d\d UTC$", Payload.Field(outcome, "reason"));
    }

    [Fact]
    public async Task ProgressThroughTheGatewayKeepsAnIdleRunAlive()
    {
        var clock = new SteppedTimeProvider();
        await using var kit = await LaunchKit.StartAsync(idleSec: 60, wallSec: 3600, timeProvider: clock);
        kit.Gateways.ProgressEvery = TimeSpan.FromMilliseconds(100);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        kit.Backend.Script = async (_, p) =>
        {
            await finish.Task;
            p.Exit(0);
        };
        await kit.Bus.PersonTellAsync("alpha", "dev1", "busy but reporting", ct: Ct);
        await Wait.UntilAsync(() => kit.Gateways.Started.Count > 0 && kit.Backend.Spawned.Count > 0, "the run started");
        var gateway = kit.Gateways.Started[0];
        // 150 s of run time in 30 s steps, well past the 60 s idle limit; each step waits for fresh progress touches
        // and for the supervisor's polls, so the idle check has looked at every new time.
        for (var step = 0; step < 5; step++)
        {
            var touched = gateway.Touches;
            clock.Advance(TimeSpan.FromSeconds(30));
            await Wait.UntilAsync(() => gateway.Touches >= touched + 2, "progress touches after the step");
            await clock.PolledAfterAsync();
            Assert.DoesNotContain(kit.Messages(), m => m.Source == "alpha/dev1" && m.Type is MessageTypes.Completed or MessageTypes.Failed);
        }
        finish.SetResult();
        var outcome = await kit.OutcomeAsync("dev1");
        Assert.Equal(MessageTypes.Completed, outcome.Type);
    }

    [Fact]
    public async Task StopOnTheCardEndsTheRunAndTheNextQueuedMemberGetsTheSlot()
    {
        await using var kit = await LaunchKit.StartAsync(limit: 1, idleSec: 3600, wallSec: 3600);
        kit.Backend.Script = (req, p) =>
        {
            if (!LaunchKit.Env(req).GetValueOrDefault("CLAUDE_CONFIG_DIR", "").Contains("dev1")) p.Exit(0);
            return Task.CompletedTask;
        };
        await kit.Bus.PersonTellAsync("alpha", "dev1", "hang", ct: Ct);
        await Wait.UntilAsync(() => kit.Registry.ForMember("alpha", "dev1") is not null, "dev1 running");
        await kit.Bus.PersonTellAsync("alpha", "dev2", "wait your turn", ct: Ct);
        await Wait.UntilAsync(async () => (await kit.Bus.TeamStatusAsync("alpha", Ct)).Single(m => m.Name == "dev2").State == "queued", "dev2 queued");
        Assert.Single(kit.Backend.Spawned);

        // The card's Stop, through the shell's RPC.
        var rpc = new RpcDispatcher(new SandboxPlatformInfo(), () => [], kit.Registry);
        var listed = (await rpc.DispatchAsync("runs.list", null, Ct))!.AsArray();
        Assert.Equal("dev1", listed.Single()!["member"]!.GetValue<string>());
        var stopped = await rpc.DispatchAsync("runs.stop", new JsonObject { ["team"] = "alpha", ["member"] = "dev1" }, Ct);
        Assert.True(stopped!["stopped"]!.GetValue<bool>());

        var outcome = await kit.OutcomeAsync("dev1");
        Assert.Equal(FailureClasses.Stopped, Payload.Field(outcome, "failureClass"));
        Assert.Equal("stopped by the person", Payload.Field(outcome, "reason"));
        Assert.Equal(MessageTypes.Completed, (await kit.OutcomeAsync("dev2")).Type);
    }

    [Theory]
    [InlineData("/home/u/.yawble/teams/alpha/members/dev1/clone", "dev1", true)]
    [InlineData(@"C:\Users\u\AppData\Local\Yawble\teams\alpha\members\dev1\clone", "dev1", true)]
    [InlineData(@"C:\Users\u\teams\alpha\members\dev10\clone", "dev1", false)]
    [InlineData("/home/u/teams/alpha/members/Manager/clone", "dev1", false)]
    public void ARequestIsMatchedToItsMemberWithEitherPathSeparator(string cwd, string member, bool expected)
    {
        var json = new JsonObject { ["process"] = new JsonObject { ["cwd"] = cwd } }.ToJsonString();
        Assert.Equal(expected, LaunchKit.IsFor(json, member));
    }

    [Fact]
    public async Task NoCredentialSetUpFailsAtOnceWithAReason()
    {
        await using var kit = await LaunchKit.StartAsync(credentials: new FakeCredentialModes(claude: CredentialMode.ClaudeSubscription, grok: null));
        kit.Backend.Script = (_, p) => { p.Exit(0); return Task.CompletedTask; };
        await kit.Bus.PersonTellAsync("alpha", "dev2", "anything", ct: Ct);
        var outcome = await kit.OutcomeAsync("dev2");
        Assert.Equal(FailureClasses.StartFailed, Payload.Field(outcome, "failureClass"));
        Assert.Contains("no model credential is set up for grok", Payload.Field(outcome, "reason"));
        // dev2's agent.failed wakes the team's Manager (a claude member), so a sandbox does start: the Manager's.
        // Wait for it, so the assertion below does not race it on any OS; only dev2 must have had none.
        Assert.Equal(MessageTypes.Completed, (await kit.OutcomeAsync("Manager")).Type);
        lock (kit.Backend.Requests) Assert.DoesNotContain(kit.Backend.Requests, r => LaunchKit.IsFor(r.Json, "dev2"));
        lock (kit.Gateways.Started) Assert.DoesNotContain(kit.Gateways.Started, g => g.Run.Member == "dev2");
    }

    [Fact]
    public async Task ASandboxRefusalFailsTheRunWithSandboxMessage()
    {
        await using var kit = await LaunchKit.StartAsync();
        kit.Backend.Refuse = new SandboxStartException(4, "the sandbox refused the request (status 4): Bubblewrap (bwrap) is not installed");
        await kit.Bus.PersonTellAsync("alpha", "dev1", "anything", ct: Ct);
        var outcome = await kit.OutcomeAsync("dev1");
        Assert.Equal(FailureClasses.StartFailed, Payload.Field(outcome, "failureClass"));
        Assert.Contains("bwrap", Payload.Field(outcome, "reason"));
        Assert.True(kit.Gateways.Started.Single(g => g.Run.Member == "dev1").Disposed);
    }

    private const string PsecRefusal =
        """{"error":{"code":"backend_unavailable","message":"ProcessContainer requires native PSEC support on this host"}}""";

    /// <summary>wxc-exec (sandbox 1.1.0) refuses a host with a structured error line on stderr and exit code -1.</summary>
    [Fact]
    public async Task TheExecutorsStructuredRefusalIsAStartFailureWithItsCode()
    {
        await using var kit = await LaunchKit.StartAsync();
        kit.Backend.ExecutorReportsOnStderr = true;
        kit.Backend.Stdout = "some prose\n" + PsecRefusal + "\n";
        kit.Backend.Script = async (_, p) => { await Task.Delay(200); p.Exit(-1); };
        await kit.Bus.PersonTellAsync("alpha", "dev1", "anything", ct: Ct);
        var outcome = await kit.OutcomeAsync("dev1");
        Assert.Equal(FailureClasses.StartFailed, Payload.Field(outcome, "failureClass"));
        Assert.Equal("the sandbox refused the run (backend_unavailable): ProcessContainer requires native PSEC support on this host",
            Payload.Field(outcome, "reason"));
    }

    [Fact]
    public async Task TheLaunchOutcomeCarriesTheRefusalCodeFromEitherRoute()
    {
        await using var kit = await LaunchKit.StartAsync();
        kit.Backend.ExecutorReportsOnStderr = true;
        kit.Backend.Stdout = PsecRefusal + "\n";
        kit.Backend.Script = async (_, p) => { await Task.Delay(200); p.Exit(-1); };
        var executor = await kit.Launcher.RunAsync(new LaunchRequest("alpha", "dev1", RunKind.Headless, "hi", null), Ct);
        Assert.Equal(RunEnd.StartFailed, executor.End);
        Assert.Equal(Yawble.Core.Sandboxing.SandboxRefusalCode.BackendUnavailable, executor.Refusal?.Code);
        Assert.Equal("backend_unavailable", executor.Details()["sandboxRefusal"]);

        kit.Backend.Refuse = new SandboxStartException(4, "the sandbox refused the request (status 4, backend_unavailable): no bwrap",
            Yawble.Core.Sandboxing.SandboxRefusal.FromStatus(4, "no bwrap"));
        var library = await kit.Launcher.RunAsync(new LaunchRequest("alpha", "dev1", RunKind.Headless, "hi", null), Ct);
        Assert.Equal(RunEnd.StartFailed, library.End);
        Assert.Equal(Yawble.Core.Sandboxing.SandboxRefusalCode.BackendUnavailable, library.Refusal?.Code);

        kit.Backend.Refuse = new SandboxStartException(4, "wxc-exec.exe is missing at C:\\x");
        var own = await kit.Launcher.RunAsync(new LaunchRequest("alpha", "dev1", RunKind.Headless, "hi", null), Ct);
        Assert.Equal(RunEnd.StartFailed, own.End);
        Assert.Null(own.Refusal);
        Assert.Null(own.Details()["sandboxRefusal"]);
    }

    [Theory]
    [InlineData(true, 1)]   // backend_unavailable exits -1, so a line before exit code 1 is the workload's
    [InlineData(false, -1)] // the in-process library refuses with a status, never on stderr
    public async Task AnErrorLineTheExecutorDidNotSendLeavesTheRunFailed(bool executor, int exitCode)
    {
        await using var kit = await LaunchKit.StartAsync();
        kit.Backend.ExecutorReportsOnStderr = executor;
        kit.Backend.Stdout = PsecRefusal + "\n";
        kit.Backend.Script = async (_, p) => { await Task.Delay(200); p.Exit(exitCode); };
        await kit.Bus.PersonTellAsync("alpha", "dev1", "anything", ct: Ct);
        var outcome = await kit.OutcomeAsync("dev1");
        Assert.NotEqual(FailureClasses.StartFailed, Payload.Field(outcome, "failureClass"));
        Assert.Equal($"the agent CLI exited with code {exitCode}", Payload.Field(outcome, "reason"));
    }

    // ------------------------------------------------------------------ a Windows host refusal, in plain words

    /// <summary>
    /// A launch host told it is Windows takes the kit's real paths as Windows paths, so a Linux or macOS home
    /// ("/home/...", "/Volumes/...") is refused before any run: these cases run on a Windows host only.
    /// </summary>
    private static void SkipOffWindows() =>
        Assert.SkipUnless(OperatingSystem.IsWindows(), "a Windows launch host needs this host's paths to be Windows paths");

    /// <summary>A Windows host whose build is read by the fake (null: it could not be read), and an executor that writes <paramref name="stderr"/> and exits.</summary>
    private static async Task<LaunchKit> WindowsKit(string stderr, int exitCode, Func<WindowsBuild?>? build = null)
    {
        SkipOffWindows();
        var kit = await LaunchKit.StartAsync(hostWith: (_, host) =>
            host with { Os = TargetOs.Windows, WindowsBuildNow = build ?? (() => new WindowsBuild(26200, 9278)) });
        kit.Backend.ExecutorReportsOnStderr = true;
        kit.Backend.Stdout = stderr;
        kit.Backend.Script = async (_, p) => { await Task.Delay(200); p.Exit(exitCode); };
        return kit;
    }

    private static Task<LaunchOutcome> RunOnce(LaunchKit kit) =>
        kit.Launcher.RunAsync(new LaunchRequest("alpha", "dev1", RunKind.Headless, "hi", null), Ct);

    private const string OnThisBuild =
        "although this PC has build 26200.9278 and the sandbox lists Windows 11 25H2 build 26200.9278 or later. Run Windows Update, then try again; " +
        "the Health tab in Settings shows the sandbox's own check.";

    private const string Baseline =
        "this host does not support the baseline Process Security Environment contract version, so the BaseContainer backend cannot be provided";

    public static TheoryData<string, string, int> HostRefusals => new()
    {
        { "plain", PsecRefusal + "\n", -1 },
        // What 1.1.0 really adds (extended_error), and fields a later one may add: still its refusal.
        { "extra fields", """{"error":{"code":"backend_unavailable","message":"no PSEC","extended_error":"0x80070032","operation":"Op","details":{"k":[1]},"future":true}}""" + "\n", -1 },
        { "byte-order mark", "\uFEFF" + PsecRefusal + "\n", -1 },
        { "warning line first", "WARNING: proxy support on Windows is best-effort\n[INFO] x\n" + PsecRefusal + "\n", -1 },
        { "terminal codes", "\u001b[31mWARNING: x\u001b[0m\r\n\u001b[0m" + PsecRefusal + "\r\n", -1 },
        { "unsupported containment", """{"error":{"code":"unsupported_containment","message":"not built in"}}""" + "\n", 1 },
        { "baseline as policy_validation", "{\"error\":{\"code\":\"policy_validation\",\"message\":\"" + Baseline + "\"}}\n", 1 },
    };

    [Theory]
    [MemberData(nameof(HostRefusals))]
    public async Task OnWindows_AHostRefusal_IsExplainedWithThisPcsBuild(string name, string stderr, int exitCode)
    {
        _ = name;
        await using var kit = await WindowsKit(stderr, exitCode);
        var outcome = await RunOnce(kit);
        Assert.Equal(RunEnd.StartFailed, outcome.End);
        Assert.NotNull(outcome.Refusal);
        Assert.Equal($"The sandbox cannot run on this Windows ({outcome.Refusal.WireCode}), " + OnThisBuild, outcome.Reason);
    }

    public static TheoryData<string, string, int, string> OtherFailures => new()
    {
        // Prose is never read: today's reason.
        { "prose only", "Error: backend_unavailable: ProcessContainer requires native PSEC support\n", -1, "the agent CLI exited with code -1" },
        // A line that is not an envelope of one key is not the executor's.
        { "extra top-level key", """{"error":{"code":"backend_unavailable","message":"x"},"hint":"update"}""" + "\n", -1, "the agent CLI exited with code -1" },
        { "on a prose line", "WARNING: " + PsecRefusal + "\n", -1, "the agent CLI exited with code -1" },
        { "unknown code", """{"error":{"code":"host_too_old","message":"update Windows"}}""" + "\n", -1, "the sandbox failed (host_too_old): update Windows" },
        { "a bad request", """{"error":{"code":"policy_validation","message":"network.allowedHosts entry 'a b' is not a host name"}}""" + "\n", 1,
            "the sandbox refused the run (policy_validation): network.allowedHosts entry 'a b' is not a host name" },
        { "a version a request raised", """{"error":{"code":"policy_validation","message":"the required Process Security Environment schema version is not supported"}}""" + "\n", 1,
            "the sandbox refused the run (policy_validation): the required Process Security Environment schema version is not supported" },
        { "a malformed request", """{"error":{"code":"malformed_request","message":"bad json"}}""" + "\n", 1, "the sandbox refused the run (malformed_request): bad json" },
        { "a runtime failure", """{"error":{"code":"backend_error","message":"boom"}}""" + "\n", -1, "the sandbox failed (backend_error): boom" },
    };

    [Theory]
    [MemberData(nameof(OtherFailures))]
    public async Task OnWindows_AnyOtherFailure_KeepsTodaysReason(string name, string stderr, int exitCode, string reason)
    {
        _ = name;
        await using var kit = await WindowsKit(stderr, exitCode);
        var outcome = await RunOnce(kit);
        Assert.Equal(reason, outcome.Reason);
        Assert.DoesNotContain("Windows Update", outcome.Reason);
    }

    [Fact]
    public async Task OnWindows_AHostRefusal_WhenTheBuildCannotBeRead_StillSaysWhatToDo()
    {
        var reads = 0;
        await using var kit = await WindowsKit(PsecRefusal + "\n", -1, () => { reads++; return null; });
        var outcome = await RunOnce(kit);
        Assert.Equal(RunEnd.StartFailed, outcome.End);
        Assert.Equal(
            "The sandbox cannot run on this Windows (backend_unavailable). Yawble needs Windows 11 24H2 build 26100.9278, 25H2 build 26200.9278, " +
            "26H2 build 26300.9550, 26H1 build 28000.2804 or later, by release; this PC's build could not be read. Run Windows Update, then try again.",
            outcome.Reason);
        Assert.Equal(2, reads); // once before the run, once for the refusal
    }

    [Fact]
    public async Task OnWindows_TheLibrarysHostRefusal_IsExplained_AndTheAppsOwnProblemIsNot()
    {
        await using var kit = await WindowsKit("", 0);
        kit.Backend.Refuse = new SandboxStartException(4, "the sandbox refused the request (status 4, backend_unavailable): no PSEC",
            SandboxRefusal.FromStatus(4, "no PSEC"));
        var library = await RunOnce(kit);
        Assert.Equal(RunEnd.StartFailed, library.End);
        Assert.Equal("The sandbox cannot run on this Windows (backend_unavailable), " + OnThisBuild, library.Reason);

        kit.Backend.Refuse = new SandboxStartException(11, "the sandbox refused the request (status 11, policy_validation): bad path",
            SandboxRefusal.FromStatus(11, "bad path"));
        Assert.Equal("the sandbox refused the request (status 11, policy_validation): bad path", (await RunOnce(kit)).Reason);

        kit.Backend.Refuse = new SandboxStartException(4, "wxc-exec.exe is missing at C:\\x");
        var own = await RunOnce(kit);
        Assert.Null(own.Refusal);
        Assert.Equal("wxc-exec.exe is missing at C:\\x", own.Reason);
    }

    [Fact]
    public async Task WithoutTheBuildCheck_AHostRefusalKeepsTodaysReason()
    {
        // A host wired without WindowsBuildNow (off Windows, LaunchWiring sets none): no build check, so no explanation.
        SkipOffWindows();
        await using var bare = await LaunchKit.StartAsync(hostWith: (_, host) => host with { Os = TargetOs.Windows, WindowsBuildNow = null });
        bare.Backend.ExecutorReportsOnStderr = true;
        bare.Backend.Stdout = PsecRefusal + "\n";
        bare.Backend.Script = async (_, p) => { await Task.Delay(200); p.Exit(-1); };
        Assert.Equal("the sandbox refused the run (backend_unavailable): ProcessContainer requires native PSEC support on this host",
            (await RunOnce(bare)).Reason);
    }

    [Fact]
    public async Task ACoreStopKillsTheSandboxAndLeavesTheRunToBeReportedInterrupted()
    {
        var kit = await LaunchKit.StartAsync();
        try
        {
            kit.Backend.Script = (_, _) => Task.CompletedTask;
            await kit.Bus.PersonTellAsync("alpha", "dev1", "hang", ct: Ct);
            await Wait.UntilAsync(() => kit.Registry.ForMember("alpha", "dev1") is not null, "dev1 running");
            await kit.Bus.DisposeAsync();
            Assert.Equal(1, kit.Backend.Spawned.Single().KillCalls);
            Assert.Equal("interrupted", kit.Records.All().Single(r => r.Member == "dev1").EndClass);
            Assert.DoesNotContain(kit.Messages(), m => m.Source == "alpha/dev1" && m.Type == MessageTypes.Failed);
        }
        finally
        {
            kit.Db.Dispose();
        }
    }

    [Fact]
    public async Task AnInteractiveSessionTakesASlotHoldsTheMembersWorkAndTakesInput()
    {
        var clock = new SteppedTimeProvider();
        await using var kit = await LaunchKit.StartAsync(limit: 1, idleSec: 60, wallSec: 3600, timeProvider: clock);
        kit.Backend.Script = (_, p) => Task.CompletedTask;
        var ended = new TaskCompletionSource<LaunchOutcome>();
        var ticket = await kit.Sessions.OpenAsync("alpha", "dev1", new PtySize(30, 100), o => ended.TrySetResult(o), Ct);
        Assert.True(await ticket.Admission);
        await Wait.UntilAsync(() => kit.Registry.ForMember("alpha", "dev1") is not null, "session running");
        var live = kit.Registry.ForMember("alpha", "dev1")!;
        Assert.Equal(RunKind.Interactive, live.Kind);
        Assert.Equal(RunKind.Interactive, kit.Backend.Requests.Single().Kind);
        Assert.Equal("session", (await kit.Bus.TeamStatusAsync("alpha", Ct)).Single(m => m.Name == "dev1").State);

        live.WriteInput("hello\r"u8);
        live.Resize(new PtySize(50, 160));
        var process = kit.Backend.Spawned.Single();
        Assert.Equal("hello\r", System.Text.Encoding.UTF8.GetString(process.InputBytes));
        Assert.Equal(new PtySize(50, 160), process.Resizes.Single());

        // No idle watchdog for a session: 2 s here is 120 s of run time against a 60 s idle limit.
        clock.Advance(TimeSpan.FromSeconds(120));
        await clock.PolledAfterAsync();
        Assert.False(ended.Task.IsCompleted);

        // While the session holds the only slot, work for dev1 and dev2 waits.
        await kit.Bus.PersonTellAsync("alpha", "dev1", "after the session", ct: Ct);
        await kit.Bus.PersonTellAsync("alpha", "dev2", "behind the session", ct: Ct);
        await Task.Delay(300, Ct);
        Assert.Single(kit.Backend.Spawned);
        await Assert.ThrowsAsync<BusRefusal>(() => kit.Sessions.OpenAsync("alpha", "dev1", PtySize.Default, ct: Ct));

        kit.Backend.Script = (_, p) => { p.Exit(0); return Task.CompletedTask; };
        Assert.True(kit.Registry.Stop("alpha", "dev1"));
        var outcome = await ended.Task;
        Assert.Equal(RunEnd.Stopped, outcome.End);
        await ticket.Completion;
        Assert.Equal("interactive", kit.Records.Get(outcome.RunKey)!.Kind);
        await kit.OutcomeAsync("dev1");
        await kit.OutcomeAsync("dev2");
    }

    [Fact]
    public async Task ASessionWaitsForASlotInFifoOrder()
    {
        await using var kit = await LaunchKit.StartAsync(limit: 1, idleSec: 3600, wallSec: 3600);
        kit.Backend.Script = (_, _) => Task.CompletedTask;
        await kit.Bus.PersonTellAsync("alpha", "dev2", "hold the slot", ct: Ct);
        await Wait.UntilAsync(() => kit.Registry.ForMember("alpha", "dev2") is not null, "dev2 running");
        var ticket = await kit.Sessions.OpenAsync("alpha", "dev1", PtySize.Default, ct: Ct);
        Assert.Equal(1, await ticket.PositionAsync());
        Assert.False(ticket.Admission.IsCompleted);
        await Assert.ThrowsAsync<BusRefusal>(() => kit.Sessions.OpenAsync("alpha", "dev2", PtySize.Default, ct: Ct));

        kit.Registry.Stop("alpha", "dev2");
        Assert.True(await ticket.Admission);
        await Wait.UntilAsync(() => kit.Registry.ForMember("alpha", "dev1") is not null, "session running");
        kit.Registry.Stop("alpha", "dev1");
        await ticket.Completion;
    }
}
