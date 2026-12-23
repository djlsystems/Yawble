using Yawble.Core.Agents;
using Yawble.Core.Bus;
using Yawble.Core.Credentials;
using Yawble.Core.Gateway;
using Yawble.Core.Policy;
using Yawble.Core.Transcripts;

namespace Yawble.Core.Launch;

/// <summary>
/// The core's launcher, built on the credential, gateway and transcript pieces (Hosting/CoreServices.cs). The app folders follow
/// the standard layout (RunLayout.Standard): &lt;app root&gt;/data is the core's --data-dir, the credentials file fallback is in
/// &lt;app root&gt;/data/credentials, and the host Grok home is &lt;app root&gt;/grok-home. Every one of them is on each
/// run's deny list. The install folder holds bin/ (yawble-bridge, yawble-grok-auth, yawble-guardcheck) and roles/: it is
/// --install-dir, else YAWBLE_INSTALL_DIR, else the folder above the core's own folder when that has bin/yawble-bridge (the
/// packaged layout resources/core + resources/bin). The agent CLIs are not in it: each run uses the CLI the person
/// installed, found by <see cref="ICliDetector"/> at launch.
/// When the layout cannot be honoured, every run fails at once with the reason (never a run with a wrong deny list).
/// </summary>
public sealed class LaunchWiring : IAsyncDisposable
{
    public const string InstallDirVariable = "YAWBLE_INSTALL_DIR";

    private readonly GatewayHost? _gatewayHost;

    /// <summary>What the doctor's gateway line tests (null when there is no launcher): the host every run's gateway starts from.</summary>
    public Func<CancellationToken, Task<string?>>? GatewayProbe =>
        _gatewayHost is { } host ? ct => Gateway.GatewaySelfTest.CheckAsync(host, TimeSpan.FromSeconds(5), ct) : null;
    private readonly GrokKeeper? _keeper;

    /// <summary>Where every run's gateway reports a host refused for not being on the allowlist (the network asks); set once the ask store is up.</summary>
    /// <summary>The gateway's latest Grok sign-in outcome (the Agents tile); null when the launcher is off.</summary>
    public GrokSignInWatch? GrokSignIn => _gatewayHost?.GrokSignIn;

    /// <summary>The one Yawble Cloud call pacer of this computer (runs.cloudPace); null when the launcher is off.</summary>
    public Gateway.CloudPacer? CloudPacer => _gatewayHost?.CloudPacer;

    public Gateway.IHostRefusals? HostRefusals
    {
        get => _gatewayHost?.Refusals;
        set
        {
            if (_gatewayHost is { } host) host.Refusals = value;
        }
    }

    private LaunchWiring(IAgentRunner runner, SandboxLauncher? launcher, GatewayHost? gatewayHost, GrokKeeper? keeper, string? problem)
    {
        Runner = runner;
        Launcher = launcher;
        _gatewayHost = gatewayHost;
        _keeper = keeper;
        Problem = problem;
    }

    /// <summary>The bus's runner: the sandbox launcher, or an <see cref="UnavailableRunner"/> naming <see cref="Problem"/>.</summary>
    public IAgentRunner Runner { get; }

    public SandboxLauncher? Launcher { get; }

    private Timer? _profileTimer;

    /// <summary>The credential service, host Grok home and keeper the launcher's gateway uses (null when off), so the
    /// Settings screens act on the same objects and the core never runs two keepers on one Grok home.</summary>
    public CredentialService? Credentials { get; private init; }

    public GrokHome? GrokHome { get; private init; }

    /// <summary>Yawble Agent's model source (Yawble Cloud, its sign-in in the credential store) the gateway and the launcher use; null when off.</summary>
    public YawbleAgentModel? YawbleAgentModel { get; private init; }

    /// <summary>The default model per built-in agent (agent_defaults, 0033).</summary>
    public Agents.AgentDefaultsStore? AgentDefaults { get; private init; }

    /// <summary>The app-private Grok home's keeper for the Settings screens: none from here (the gateway's keeper
    /// renews the person's own Grok home and is not shared).</summary>
    public GrokKeeper? Keeper => null;

    /// <summary>What the gateway keeper's last <c>grok models</c> printed, for the model pickers (it is never run for them).</summary>
    public string? GrokModelsOutput() => _keeper?.ModelsOutput;

    /// <summary>The model list <paramref name="cli"/>'s last run fetched through the gateway (Copilot), or null.</summary>
    public IReadOnlyList<string>? ModelsSeen(Policy.AgentCli cli) => _gatewayHost?.ModelLists.For(cli);

    /// <summary>The person's own CLI settings (read only), whose model a member with none and no agent default is launched with.</summary>
    public Agents.ICliModelSettings? ModelSettings { get; private init; }

    /// <summary>The sweep of members' sandbox profiles and temp folders, whose launch counts the launcher keeps; null without a launcher.</summary>
    public Sandboxing.RunProfileCleanup? ProfileCleanup { get; private init; }

    public string? Problem { get; }

    public static LaunchWiring Create(string dataDir, string connectionString, ICliDetector clis, string? installDir,
        RunRegistry registry, Func<string, string?> env, Action<string>? log = null, bool startKeeper = true)
    {
        LaunchWiring Unavailable(string problem)
        {
            log?.Invoke("the sandbox launcher is off: " + problem);
            return new LaunchWiring(new UnavailableRunner("no agent launcher: " + problem), null, null, null, problem);
        }

        var data = Path.GetFullPath(dataDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!string.Equals(Path.GetFileName(data), "data", StringComparison.Ordinal))
            return Unavailable($"the data folder must be <app root>/data, so that each run's deny list covers it (got {data})");
        var appRoot = Path.GetDirectoryName(data)!;

        var install = ResolveInstallDir(installDir, env);
        if (string.IsNullOrEmpty(install))
            return Unavailable($"no install folder: pass --install-dir <install> or set {InstallDirVariable} (it holds bin/yawble-bridge)");

        var credentials = CredentialService.ForThisMachine(Path.Combine(data, "credentials"), connectionString, log);
        if (credentials.FallbackWarning is { } warning) log?.Invoke(warning);
        var grokHome = new GrokHome(Path.Combine(appRoot, GrokHome.FolderName)).EnsureCreated();
        // Grok's sign-in is held by the gateway: read from the person's OWN Grok home (GROK_HOME or ~/.grok)
        // at every request; the keeper has the person's own grok renew it before it expires. The sandbox gets only the
        // placeholder (yawble-grok-auth). This home and keeper stay inside the gateway: the Settings screens keep the
        // app-private home, so nothing there can sign the person out of their own grok.
        var personsGrok = GrokHome.OfThisComputer(env);
        GrokKeeper? keeper = startKeeper
            ? new GrokKeeper(personsGrok, new GrokKeeperOptions
            {
                GrokBinary = Agents.HostCli.Path(clis, "grok") ?? "grok-not-installed",
                ResolveBinary = () => Agents.HostCli.Path(clis, "grok"),
                Log = log,
            })
            : null;

        // Claude's sign-in is held by the gateway: read from the person's own host sign-in at every request,
        // renewed by the person's own claude on the host when it is about to expire (macOS: from the login Keychain).
        var claudeHost = ClaudeHostSession.ForThisHost(env, () => Agents.HostCli.Path(clis, "claude"), log);
        // Yawble Agent's model calls: the one upstream its model source names (the linked site's Yawble Cloud model proxy).
        var yawbleAgent = new YawbleAgentModel(credentials);
        var gatewayHost = new GatewayHost(new GatewayCredentials(credentials, personsGrok, keeper, claudeHost: claudeHost,
            codexHost: new CodexHostSession(CodexHostSession.DefaultAuthFile(env), () => Agents.HostCli.Path(clis, "codex"), log),
            yawbleAgent: yawbleAgent), new GatewayLog(connectionString),
            new RunTokenRegistry())
        {
            // Read the web's CA: made on first use, its key in the credential store (ReadWebCa).
            ReadWebCa = new ReadWebCa(credentials.Store),
            // The model lists runs were answered (Copilot has no listing command), ids only.
            ModelLists = new ModelListsSeen(Path.Combine(data, "model-lists.json")),
        };
        // Every run of this launcher is a member's: on Windows each starts on a hidden desktop of its own (HiddenDesktops).
        ISandboxBackend backend = OperatingSystem.IsWindows()
            ? new WxcExecBackend(Path.Combine(AppContext.BaseDirectory, "wxc-exec.exe"), Path.Combine(data, "requests"),
                HiddenDesktops.ForThisComputer(log), RunOwner.Member)
            : new NativeSandboxBackend(RunScopes.ForThisHost);
        // macOS: the per-user temp folder each run's own short folder goes in; what a crash or restart left there is
        // removed now (no run of this core is live yet). Another app instance of the same user shares that folder: the
        // owner marker beside each run folder (this core's data folder, pid and start time) keeps a live core's folders.
        var userTemp = Sandboxing.RunTempFolder.DarwinUserTempDir() is { } t ? HostPathCanonicalizer.Canonicalize(t) : null;
        var runTempOwner = userTemp is not null ? Sandboxing.RunTempOwner.ForThisProcess(data) : null;
        if (userTemp is not null)
        {
            var swept = Sandboxing.RunTempFolder.Sweep(userTemp, name => registry.All().Any(r => Sandboxing.RunTempFolder.Name(r.RunKey) == name), runTempOwner);
            if (swept.Count > 0) log?.Invoke($"removed {swept.Count} leftover run temp folder(s) from {userTemp}");
        }
        var host = new LaunchHost(TargetOsExtensions.Host, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            appRoot, Path.GetFullPath(install), clis, HostPathCanonicalizer.Canonicalize,
            // Read at every run: a git or Node.js installed while the app runs is on the next run's PATH.
            UserTempDir: userTemp, RunTempOwner: runTempOwner, ToolsNow: () => HostTools.DetectSet(appRoot),
            WindowsBuildNow: OperatingSystem.IsWindows() ? Sandboxing.WindowsBuildCheck.ReadThisPc : null);
        if (OperatingSystem.IsWindows() && Sandboxing.WindowsBuildCheck.ReadThisPc() is { } windowsBuild
            && Sandboxing.WindowsBuildCheck.Check(windowsBuild) is { Supported: false, Message: { } tooOld })
            log?.Invoke("the sandbox cannot run on this PC: " + tooOld);
        // Paths are canonicalised (symlinks resolved) before they are compared or handed to the sandbox.
        var agentDefaults = new Agents.AgentDefaultsStore(connectionString);
        var modelSettings = Agents.CliModelSettings.ForThisComputer();
        // Windows: each run leaves a profile folder and the tests leave temp files in the member's home; they are removed
        // at core start and once a day, for a member with nothing going (and a run's end removes its member's profiles).
        var memberDirectory = new SqliteMemberDirectory(connectionString, envVault: new Teams.TeamEnvVault(credentials.Store, log));
        // A copy of a Cursor sign-in a crashed trial run left in a member's Grok home is removed now (no run of this core is
        // live yet), with the trial's switch on or off.
        try
        {
            var removedCopies = GrokSignInTrial.SweepAll(host.AppDataRoot,
                memberDirectory.All().Select(m => (string.IsNullOrEmpty(m.Folder) ? m.Team : m.Folder, m.Member)), log);
            if (removedCopies > 0) log?.Invoke($"removed {removedCopies} leftover Cursor sign-in copy(ies) from members' Grok homes");
        }
        catch (Exception e) when (e is not OutOfMemoryException) { log?.Invoke("the sweep of leftover sign-in copies failed: " + e.GetType().Name); }
        var profileCleanup = new Sandboxing.RunProfileCleanup(new Sandboxing.DiskProfileFiles(), TimeProvider.System,
            (team, member) => registry.ForMember(team, member) is not null, new Sandboxing.MemberRunFlags(), log);
        Timer? profileTimer = null;
        if (OperatingSystem.IsWindows())
        {
            void SweepProfiles()
            {
                try
                {
                    profileCleanup.SweepAll(host.AppDataRoot, memberDirectory.All().Select(m => (m.Team, string.IsNullOrEmpty(m.Folder) ? m.Team : m.Folder, m.Member)));
                }
                catch (Exception e) when (e is not OutOfMemoryException) { log?.Invoke("profile cleanup failed: " + e.Message); }
            }
            profileTimer = new Timer(_ => SweepProfiles(), null, TimeSpan.Zero, TimeSpan.FromDays(1));
        }
        var launcher = new SandboxLauncher(host, memberDirectory,
            new PolicyStore(connectionString, canonicalize: HostPathCanonicalizer.Canonicalize),
            // Each CLI's own sign-in on this host; the app's credential store is a source for Yawble Agent's model only.
            new HostSignInModes(yawbleAgent), new GatewayRunFactory(gatewayHost, new ReadWebSetting(connectionString), log: log), backend,
            new RunRecordStore(connectionString), registry,
            transcripts: new StoreTranscripts(new TranscriptStore(data, connectionString)), agentDefaults: agentDefaults,
            log: log, cliSettings: modelSettings, profileCleanup: profileCleanup);
        return new LaunchWiring(new SandboxAgentRunner(launcher), launcher, gatewayHost, keeper, null)
        {
            _profileTimer = profileTimer,
            ProfileCleanup = profileCleanup,
            AgentDefaults = agentDefaults,
            ModelSettings = modelSettings,
            Credentials = credentials,
            GrokHome = grokHome,
            YawbleAgentModel = yawbleAgent,
        };
    }

    /// <summary>--install-dir, else YAWBLE_INSTALL_DIR, else the packaged layout (the core in &lt;install&gt;/core).</summary>
    public static string? ResolveInstallDir(string? installDir, Func<string, string?> env)
    {
        if (!string.IsNullOrEmpty(installDir)) return Path.GetFullPath(installDir);
        if (env(InstallDirVariable) is { Length: > 0 } fromEnv) return Path.GetFullPath(fromEnv);
        var above = Path.GetDirectoryName(Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar));
        var bridge = OperatingSystem.IsWindows() ? "yawble-bridge.exe" : "yawble-bridge";
        return above is not null && File.Exists(Path.Combine(above, "bin", bridge)) ? above : null;
    }

    public async ValueTask DisposeAsync()
    {
        if (_profileTimer is not null) await _profileTimer.DisposeAsync();
        if (_keeper is not null) await _keeper.DisposeAsync();
        _gatewayHost?.Dispose();
    }
}

/// <summary>What runs a script's member's bus run (a tell to it): the script runner.</summary>
public interface IScriptMemberRuns
{
    bool IsScriptMember(long memberId);
    Task<RunResult> RunForBusAsync(RunContext run, CancellationToken ct);
}

/// <summary>
/// The bus's runner, dispatching by member kind: a script's member's run goes to the script runner (through
/// <see cref="IScriptMemberRuns"/>), an agent's to the wrapped sandbox launcher,
/// unchanged. With no script runner set every run is an agent's.
/// </summary>
public sealed class ScriptDispatchRunner(IAgentRunner agents, Func<IScriptMemberRuns?> scripts) : IAgentRunner
{
    public IAgentRunner Agents { get; } = agents;

    public Task<RunResult> RunAsync(RunContext run, CancellationToken ct) =>
        scripts() is { } s && s.IsScriptMember(run.Member.Id) ? s.RunForBusAsync(run, ct) : Agents.RunAsync(run, ct);
}