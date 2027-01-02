using Yawble.Core.Guardrail;
using Yawble.Core.Ipc;
using Yawble.Core.Sandboxing;
using Yawble.Core.Scripts;
using Yawble.Core.Storage;
using Yawble.Core.Tasks;
using JsonRoute = System.Func<string, System.Text.Json.Nodes.JsonObject?, System.Threading.CancellationToken, System.Threading.Tasks.Task<System.Text.Json.Nodes.JsonNode?>>;

namespace Yawble.Core.Hosting;

/// <summary>
/// The core's services, made and wired in one place: <see cref="ComposeAsync"/> constructs them over a migrated data
/// folder, in the order the Make methods are called, and gives each the others it works with.
///
/// A service gets what exists before it through its constructor or its initializer. What is made after it reaches it
/// in one of three ways, each in a method of its own:
/// - A Bind method closes a cycle (the bus runs script members through the script runner, which decides and tells
///   through the bus) or hands a service to one made before it. A reference a constructor's function reads is a
///   <see cref="Late{T}"/>.
/// - A Subscribe method sets what a service calls when something a screen shows changed.
/// - <see cref="BindCompanionHost"/> is called by the process once its control endpoint is open.
/// <see cref="Wiring"/> lists every member set this way, and the composition stops with the name of one a start needs
/// and does not have (<see cref="CoreWiringException"/>) before the Cloud Link starts and before any endpoint opens.
///
/// The bus runs from <see cref="StartBusAsync"/> on: the members it gets afterwards are null until their Bind method ran.
/// Disposing gives the services back in the reverse of the order they were made in.
/// </summary>
public sealed class CoreServices : IAsyncDisposable
{
    private const string NoRepositories = "when the data folder is not <app root>/data: the teams have no repositories";
    private const string NoLauncher = "when the sandbox launcher is off on this computer";

    private readonly CoreHost _host;
    private readonly string _dataDir;
    private readonly HttpClient _chatDeletionHttp = new() { Timeout = TimeSpan.FromSeconds(30) };
    private readonly string _database;
    private readonly Func<string, string?> _env;
    private readonly Action<string> _log;
    private readonly bool _fakePty;
    /// <summary>The services disposing gives back, in the order they were made: disposed last to first.</summary>
    private readonly List<(string Service, Func<ValueTask> Dispose)> _owned = [];

#if YAWBLE_TEST_RUNNERS
    private readonly Late<Yawble.Core.Bus.BusEngine> _busForFakePty = new("FakePtyRunner's bus", nameof(BindBusToFakePtyRunner));
#endif
    private readonly Late<ScriptRunner> _scriptRunnerForBus = new("ScriptDispatchRunner's script runner", nameof(BindScriptRunnerToBus));
    private readonly Late<JsonRoute> _boardForConcierge = new("the Concierge route's Board", nameof(BindBoardToConcierge));
    private readonly Late<Yawble.Core.Ops.DoctorRpc> _doctorForConcierge = new("the Concierge route's doctor", nameof(BindDoctorAndBackupsToConcierge));
    private readonly Late<BackupRpc> _backupsForConcierge = new("the Concierge route's backups", nameof(BindDoctorAndBackupsToConcierge));
    private readonly Late<RpcDispatcher> _dispatcherForLink = new("CloudLink's dispatcher", nameof(BindDispatcherToLink));
    private readonly Late<Yawble.Core.Agents.Profiles.AgentProfileStore> _profilesForChangeLog = new("AgentChangeLog's profile store", nameof(BindProfilesToChangeLog));
    private readonly Late<Yawble.Core.Companion.CompanionHost> _companionHost = new("CompanionRpc's host", nameof(BindCompanionHost));
    // A script's integration calls go through IntegrationService, which is made after the script runner: a call waits for it.
    private readonly TaskCompletionSource<Yawble.Core.Integrations.IntegrationService> _integrationsReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // So do a script's host tasks (null: there are none on this computer).
    private readonly TaskCompletionSource<IScriptHostTasks?> _scriptHostTasksReady = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private Yawble.Core.Launch.SqliteMemberDirectory _memberDirectory = null!;
    private Yawble.Core.Credentials.GrokHome _grokHome = null!;
    private Yawble.Core.Credentials.GrokKeeper _grokKeeper = null!;
    private Yawble.Core.Credentials.YawbleAgentModel _yawbleAgent = null!;
    private Yawble.Core.Credentials.FileIssuedKeyLedger _issuedKeys = null!;

    /// <summary>The org actions' undo journal (30 days, on this computer only).</summary>
    public Yawble.Core.Link.OrgUndoJournal OrgJournal { get; private set; } = null!;

    /// <summary>How an org action's yawble-agent task is launched and undone (its Environment takes more variables).</summary>
    public Yawble.Core.Link.YawbleAgentSteps OrgAgentSteps { get; private set; } = null!;
    private Yawble.Core.Concierge.ConciergeHostTasks? _conciergeHostTasks;
    private Yawble.Core.Agents.ICliModelSettings _cliModelSettings = null!;
    private Yawble.Core.Agents.Profiles.AgentProfileRpc _agentProfileRpc = null!;
    private Yawble.Core.Logs.LogTail _logTail = null!;
    private Yawble.Core.Ops.DoctorRpc _doctorRpc = null!;
    private BackupRpc _backupRpc = null!;
    private Yawble.Core.Companion.CompanionHost _companionStarting = null!;
    private Yawble.Core.Companion.CompanionRpc _companionRpc = null!;
    private Yawble.Core.Agents.AgentInfoRpc? _agentInfoRpc;

    private CoreServices(CoreHost host)
    {
        _host = host;
        _dataDir = host.DataDir;
        _database = $"Data Source={CoreHost.DatabasePath(host.DataDir)}";
        _env = host.Env;
        _log = host.Log;
#if YAWBLE_TEST_RUNNERS
        _fakePty = host.Env(Yawble.Core.Bus.BusHost.RunnerVariable) == "fake-pty";
#else
        // A Release core has no test runners: it runs the real runner and says the switches it was given are ignored.
        _fakePty = false;
        Yawble.Core.Bus.TestRunnerSwitches.LogIgnored(host.Env, host.Log);
#endif
    }

    public Yawble.Core.Agents.ICliDetector Clis => _host.Clis;
    public Yawble.Core.Policy.PolicyStore Policies { get; private set; } = null!;
    public Yawble.Core.Ui.AppEvents Events { get; private set; } = null!;
    public Yawble.Core.Ui.ChangeEvents Changes { get; private set; } = null!;
    public Yawble.Core.Integrations.HostEvents HostEvents { get; private set; } = null!;
    public Yawble.Core.Integrations.ShellWebsiteHost WebsiteHost { get; private set; } = null!;
    public Yawble.Core.Ui.TerminalHub Terminals { get; private set; } = null!;
    public Yawble.Core.Launch.RunRegistry Runs { get; private set; } = null!;
    /// <summary>Every member run's processes, marked while it goes and ended with it (and at start-up, by the sweep, at quit).</summary>
    public Yawble.Core.Launch.RunProcessKeeper RunProcesses { get; private set; } = null!;

    /// <summary>The memory budget's start gate over the going runs' measured memory.</summary>
    public Yawble.Core.Scheduling.RunMemoryGate RunMemory { get; private set; } = Yawble.Core.Scheduling.RunMemoryGate.Open;

    /// <summary>The kernel paged pool against the thresholds of the global policy (ok, warn, hold, not applicable).</summary>
    public Yawble.Core.Ops.KernelMemoryWatchdog KernelMemory { get; private set; } = null!;
    private Yawble.Core.Ops.KernelMemoryRpc _kernelMemoryRpc = null!;
    public Yawble.Core.Teams.GitService Git { get; private set; } = null!;
    public Yawble.Core.Launch.LaunchWiring Launch { get; private set; } = null!;
    public Yawble.Core.Credentials.CredentialService Credentials { get; private set; } = null!;
    public Yawble.Core.Teams.TeamEnvVault TeamEnv { get; private set; } = null!;

    public Yawble.Core.Teams.TeamMoveIdentity MoveIdentity { get; private set; } = null!;
    public Yawble.Core.Skills.SkillCatalog Skills { get; private set; } = null!;
    public Yawble.Core.Bus.BusEngine Bus { get; private set; } = null!;
    public ScriptStore ScriptStore { get; private set; } = null!;
    public ScriptFolders ScriptFolders { get; private set; } = null!;
    public ScriptRunner ScriptRunner { get; private set; } = null!;
    public ScriptProposals ScriptProposals { get; private set; } = null!;
    public ScriptTools ScriptTools { get; private set; } = null!;
    public Yawble.Core.Agents.Profiles.AgentProfileStore AgentResolver { get; private set; } = null!;
    public Yawble.Core.Ui.MemberLayouts Layouts { get; private set; } = null!;
    /// <summary>The window's operations (teams, members, policies, terminals, the Monitor).</summary>
    public Yawble.Core.Ui.UiRpc Window { get; private set; } = null!;
    public GuardrailService Guardrail { get; private set; } = null!;
    public Yawble.Core.Agents.AgentTestSessions AgentTests { get; private set; } = null!;
    /// <summary>Where the Concierge's tools go: the Board, the doctor's list and fixes, a backup now, else the window's operations.</summary>
    public JsonRoute ConciergeRoute { get; private set; } = null!;
    public Yawble.Core.Concierge.ConciergeService Concierge { get; private set; } = null!;
    public Yawble.Core.Link.CloudLink Link { get; private set; } = null!;
    public Yawble.Core.Connections.ConnectionService Connections { get; private set; } = null!;
    public Yawble.Core.Integrations.IntegrationService Integrations { get; private set; } = null!;
    public Yawble.Core.Integrations.NetworkAskService NetworkAsks { get; private set; } = null!;
    public Yawble.Core.Integrations.ToolAskService ToolAsks { get; private set; } = null!;
    public Yawble.Core.Integrations.FolderAskService FolderAsks { get; private set; } = null!;
    public Yawble.Core.Board.BoardService Board { get; private set; } = null!;
    public Yawble.Core.Agents.AgentDefaultsStore AgentDefaults { get; private set; } = null!;
    public Yawble.Core.Agents.Profiles.AgentChangeLog AgentChangeLog { get; private set; } = null!;
    public Yawble.Core.Agents.Profiles.AgentProfileStore AgentProfiles { get; private set; } = null!;
    public Yawble.Core.Updates.UpdateService Updates { get; private set; } = null!;

    /// <summary>Update automatically: the quiet-moment check behind the setting; the window runs the install it decides on.</summary>
    public Yawble.Core.Updates.AutoRestart AutoRestart { get; private set; } = null!;
    public Yawble.Core.Logs.LogService Logs { get; private set; } = null!;
    public Yawble.Core.Ops.DoctorService Doctor { get; private set; } = null!;
    public Yawble.Core.Companion.CompanionService Companion { get; private set; } = null!;
    /// <summary>The yawble-companion program of this install, or null when the install has none.</summary>
    public string? CompanionBinary { get; private set; }
    public Yawble.Core.Concierge.ConciergeApprovals Approvals { get; private set; } = null!;
    public Yawble.CodeBrowser.CodeBrowserService CodeBrowser { get; private set; } = null!;
    public Yawble.Core.Link.OrgSummaryService OrgSummary { get; private set; } = null!;
    public Yawble.Core.Uploads.UploadStore Uploads { get; private set; } = null!;
    /// <summary>Answers every call of the window and of a Cloud Link viewer.</summary>
    public RpcDispatcher Dispatcher { get; private set; } = null!;

    /// <summary>
    /// Makes and wires every service, checks the wiring (<see cref="Wiring"/>) and starts the Cloud Link. When a step
    /// throws, the services made so far are disposed, last to first, and the exception goes on.
    /// </summary>
    public static async Task<CoreServices> ComposeAsync(CoreHost host)
    {
        var core = new CoreServices(host);
        try
        {
            core.MakeScreenChannels();
            core.MakeLauncher();
            await core.StartBusAsync();
            core.MakeScripts();
            core.MakeWindow();
            core.MakeConcierge();
            core.MakeLinkAndIntegrations();
            core.MakeHostTasks();
            core.MakeBoard();
            core.SubscribeScreenRefreshes();
            core.MakeAgentProfiles();
            core.MakeUpkeep();
            core.MakeCompanion();
            if (host.PeriodicDoctor)
            {
                core.StartPeriodicDoctor();
                core.KernelMemory.Start();
            }
            core.MakeDispatcher();
            core.SubscribeDispatcherChanges();
            core.BindDispatcherToWindow();
            core.BindAutoRestart();
            core.Wiring().Verify();
            core.Link.Start();
            return core;
        }
        catch
        {
            await core.DisposeAsync();
            throw;
        }
    }

    // ---------------------------------------------------------------- making the services, in this order

    /// <summary>The policy store, the push channel to the shell and the terminal channels.</summary>
    private void MakeScreenChannels()
    {
        Policies = new Yawble.Core.Policy.PolicyStore(
            _database, Yawble.Core.Policy.PolicyStore.ThroughSandbox, Yawble.Core.Policy.HostPathCanonicalizer.Canonicalize);
        Events = new Yawble.Core.Ui.AppEvents();
        // "Something a screen shows changed": a burst of changes is one event (Ui/ChangeEvents.cs). The screens read again on it.
        Changes = Own(new Yawble.Core.Ui.ChangeEvents(name => Events.Publish(name, null)));
        // Pushes for the app's window on this computer only (website requests): never given to the Cloud Link.
        HostEvents = new Yawble.Core.Integrations.HostEvents();
        WebsiteHost = new Yawble.Core.Integrations.ShellWebsiteHost(HostEvents, Yawble.Core.Integrations.ShellWebsiteHost.WebsiteTimeout);
        Terminals = new Yawble.Core.Ui.TerminalHub(Events);
    }

    /// <summary>
    /// The launcher: sandboxes left open by a previous core died with it; record them interrupted. The registry
    /// backs runs.list / runs.stop. The launcher runs on the gateway, credentials and transcripts (LaunchWiring).
    /// </summary>
    private void MakeLauncher()
    {
        new Yawble.Core.Launch.RunRecordStore(_database).MarkOpenInterrupted();
        Runs = new Yawble.Core.Launch.RunRegistry();
        // Nothing a member run starts outlives it: what an earlier session's runs left running is ended now, before any run
        // starts; each run's processes are marked while it goes, ended with it, swept every 10 minutes and at quit.
        RunProcesses = Own(new Yawble.Core.Launch.RunProcessKeeper(Runs, Path.Combine(_dataDir, Yawble.Core.Launch.RunProcessKeeper.FileName),
            Yawble.Core.Launch.SystemRunProcessOs.Instance, log: line => _log($"run processes: {line}")));
        RunProcesses.CleanUpEarlierSession();
        // A sign-in copy a crash left in a member's home goes now: the earlier session's processes, which could hold it open,
        // are ended, and there is no launcher yet, so no run can start before this is done.
        if (Yawble.Core.Bus.BusHost.AppRootFor(_dataDir) is { } signInRoot)
            Yawble.Core.Launch.AntigravitySignInFile.RemoveAll(signInRoot, line => _log($"launch: {line}"));
        RunProcesses.Start();
        // The memory budget for agent runs (app.runMemoryMb, else 60% of this computer's memory, read at every check): a
        // queued run starts only while the going runs' measured memory is below it, a run started since the last measure counted at an estimate until measured.
        RunMemory = new Yawble.Core.Scheduling.RunMemoryGate(
            Yawble.Core.Scheduling.PolicyRunMemoryBudget.From(_database, line => _log($"bus: {line}")), RunProcesses.MeasuredMemory);
        RunProcesses.Measured += RunMemory.Measured;
        // The kernel memory watchdog: the paged pool as a share of RAM against app.kernelPoolWarnPercent and
        // app.kernelPoolHoldPercent (read at each sample); sampling starts with the periodic checks.
        KernelMemory = Own(Yawble.Core.Ops.KernelMemoryWatchdog.From(_database, _host.KernelPool, _log));
        _kernelMemoryRpc = new Yawble.Core.Ops.KernelMemoryRpc(KernelMemory);
        // git, found where it is installed even when this process's PATH predates the install (its folder goes first on PATH).
        Git = new Yawble.Core.Teams.GitService(new Yawble.Core.Teams.SystemGitHost());
        _host.EnsureGitOnPath();
        Launch = OwnAsync(Yawble.Core.Launch.LaunchWiring.Create(
            _dataDir, _database, Clis, _host.InstallDir, Runs, _env,
            line => _log($"launch: {line}")));
        // The credential service (OS store, or the 0600 file in data/credentials/): the launcher's own when it is on.
        Credentials = Launch.Credentials ?? _host.CredentialsWithoutLauncher(Path.Combine(_dataDir, "credentials"), _database, _log);
        // Yawble Agent's model source: ONE instance for the gateway, the launcher, the Agents tile and the screens (a Yawble Cloud
        // sign-in in progress and the cloud's last refusal are kept in it). Its Cloud Link is bound once the link exists.
        _yawbleAgent = Launch.YawbleAgentModel ?? new Yawble.Core.Credentials.YawbleAgentModel(Credentials);
        _yawbleAgent.Log ??= line => _log($"credentials: {line}");
        RemoveRetiredYawbleAgentKey();
        // The teams' environment values are encrypted in the database under a key in the credential store. A value stored
        // unencrypted (a database from a version that kept them so, or a restored backup of one) is encrypted here, before
        // the bus or a run reads any.
        TeamEnv = new Yawble.Core.Teams.TeamEnvVault(Credentials.Store, _log);
        TeamEnv.SealStored(_database);
        // Team moves: this computer's key and the computers it compared codes with. Nothing is read or made until first use.
        MoveIdentity = new Yawble.Core.Teams.TeamMoveIdentity(Credentials.Store, _dataDir, log: line => _log?.Invoke("team moves: " + line));
        // Every sandbox the launcher registers streams into its member's terminal channel (live output and replay).
        _memberDirectory = new Yawble.Core.Launch.SqliteMemberDirectory(_database, envVault: TeamEnv);
        Own(new Yawble.Core.Ui.RunTerminalBridge(Runs, Terminals, (team, member) => _memberDirectory.Find(team, member)?.Id,
            Yawble.Core.Agents.AgentTestSessions.ChannelFor));
        // The skills agents load over the bus (built-in, plus the person's own in the database).
        Skills = new Yawble.Core.Skills.SkillCatalog(_database);
    }

    /// <summary>
    /// The bus: recovers interrupted runs and the run queue, then pumps. The runner is the sandbox launcher
    /// (YAWBLE_RUNNER=fake-pty only in the UI tests). The global run limit is app.maxConcurrentAgents of the global
    /// policy, read at every admission.
    /// </summary>
    private async Task StartBusAsync()
    {
#if YAWBLE_TEST_RUNNERS
        Yawble.Core.Bus.IAgentRunner? uiRunner = _fakePty
            ? new Yawble.Core.Ui.FakePtyRunner(Terminals,
                id => _busForFakePty.OrNull?.MemberAsync(id).GetAwaiter().GetResult()?.Cli ?? "claude",
                int.TryParse(_env(Yawble.Core.Bus.TestRunnerSwitches.TicksVariable), out var fakeTicks) ? fakeTicks : 8)
            : null;
#else
        Yawble.Core.Bus.IAgentRunner? uiRunner = null;
#endif
        Bus = OwnAsync(await Yawble.Core.Bus.BusHost.StartAsync(
            _database, _env, line => _log($"bus: {line}"),
            Launch.Runner, uiRunner, Yawble.Core.Scheduling.PolicyRunLimit.From(_database, line => _log($"bus: {line}")),
            // Each run works in the member's own clone of the team repository (<app root>/teams/...).
            appDataRoot: Yawble.Core.Bus.BusHost.AppRootFor(_dataDir),
            skills: Skills,
            availableAgents: ct => Yawble.Core.Agents.AgentReadiness.ChoicesAsync(Clis, ct),
            // A script's member's runs go to the script runner, agents' to the launcher.
            wrapRunner: r => new Yawble.Core.Launch.ScriptDispatchRunner(r, () => _scriptRunnerForBus.OrNull),
            envVault: TeamEnv,
            memoryGate: RunMemory,
            kernelHold: Yawble.Core.Scheduling.KernelHoldGate.Of(KernelMemory)));
        // The runs' memory measured again (after the gate has counted it): a run waiting for memory may start.
        RunProcesses.Measured += Bus.MemoryMeasured;
#if YAWBLE_TEST_RUNNERS
        BindBusToFakePtyRunner();
#endif
    }

    /// <summary>
    /// Scripts: each a folder of JavaScript files under &lt;data&gt;/scripts/&lt;key&gt;, belonging to no team. A team that enabled a
    /// script has a member of kind script for it; a run is that team's, by the person's Node.js in that member's own sandbox
    /// through the launcher, like an agent of the team. Up to four runs go at once (Settings > Scripts sets another number),
    /// apart from the agents' run limit. A trigger aimed at a script's member starts a run; so does a tell to it.
    /// </summary>
    private void MakeScripts()
    {
        var scriptsRoot = Path.Combine(_dataDir, "scripts");
        ScriptStore = new ScriptStore(_database);
        ScriptFolders = new ScriptFolders(scriptsRoot, new Yawble.Core.Teams.HostGit(Path.Combine(scriptsRoot, ".gitconfig-empty")));
        // A script's folder at <team id>/<key> moves to <key>. A folder that cannot be moved stays, is read where it is,
        // and is tried again at the next start.
        try { ScriptFolderMove.Run(ScriptStore, ScriptFolders, line => _log($"scripts: {line}")); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log($"scripts: the scripts' folders could not be looked through: {e.Message}"); }
        ScriptRunner = new ScriptRunner(ScriptStore, ScriptFolders,
            Launch.Launcher is { } scriptLauncher ? new SandboxScriptLauncher(scriptLauncher) : new NoScriptLauncher(Launch.Problem),
            new NodeProgram(), ScriptStore.RunLimit, Path.Combine(scriptsRoot, ".runs"), log: line => _log($"scripts: {line}"))
        {
            Decisions = new BusScriptDecisions(Bus),
            // Script runs wait for the memory budget as the bus's runs do.
            MemoryGate = RunMemory.TryStart,
            // And the kernel memory watchdog's hold, as the bus's runs do.
            KernelHold = Yawble.Core.Scheduling.KernelHoldGate.Of(KernelMemory),
            // A script's member has a clone of its team's repositories, like an agent member.
            Repos = Bus.Repos is { } scriptRepos ? new TeamScriptRepos(scriptRepos) : null,
            Calls = new ScriptCalls(new BusScriptTells(Bus), ScriptStore,
                new IntegrationScriptApi(_integrationsReady.Task),
                TeamDocumentsOf, ScriptStore.TellOtherTeams,
                // What a run may attach to a tell: files in its team's documents and in the folders granted to its member or its team.
                script => [.. new[] { TeamDocumentsOf(script.Team) }.OfType<string>(),
                    .. Policies.ScriptMemberFolders(script.MemberId, new Yawble.Core.Policy.PolicyPaths(Yawble.Core.Policy.TargetOsExtensions.Host,
                        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))).Select(g => g.Path)],
                // A script reads and files mail in the mailboxes turned on for its team.
                mailboxes: new Yawble.Core.Integrations.IntegrationTeamMailboxes(_integrationsReady.Task))
            {
                // The names a team move changed: the team's scripts go on using the old ones.
                NameFor = (team, name) => Yawble.Core.Integrations.IntegrationService.ScriptNameFor(_database, team, name),
                // A script's hostTask asks for one of its team's host tasks, as an agent of the team does.
                HostTasks = _scriptHostTasksReady.Task,
                // A script's heavyWork takes the heavy-work lease the agents take.
                HeavyWork = new BusScriptHeavyWork(Bus),
            },
        };
        BindScriptRunnerToBus();
        // The runs' memory measured again: a script run waiting for memory starts once it has freed.
        RunProcesses.Measured += ScriptRunner.LimitChanged;
        // The kernel memory watchdog leaves hold, or Run anyway turns on: held agent and script runs start at once.
        Yawble.Core.Scheduling.KernelHoldGate.ReadmitOnChange(KernelMemory, Bus.KernelHoldChanged, ScriptRunner.LimitChanged);
        // A team's agents list and run the saved scripts enabled on it, and its Manager proposes one, through the bus tools.
        ScriptProposals = new ScriptProposals(_database);
        ScriptTools = new ScriptTools(ScriptStore, ScriptFolders, ScriptRunner, ScriptProposals);
        BindScriptToolsToBus();
        ScriptRunner.ResumeInterrupted();
    }

    /// <summary>The window's operations, with what they stand on: the agents' resolver, the members' layouts, the Grok home, the terminals.</summary>
    private void MakeWindow()
    {
        // A member's cli is a built-in's id or a custom agent's name: every site resolves it through this (base CLI, argv changes, default model).
        AgentResolver = Yawble.Core.Agents.Profiles.AgentProfileStore.ForReading(_database);
        Bus.AgentResolver = AgentResolver;
        // "Pause and let current work finish": each change of a team's drain, and what it still waits for, goes to the window.
        Bus.DrainProgress = s =>
        {
            Events.Publish(Yawble.Core.Bus.BusEngine.DrainEvent, new System.Text.Json.Nodes.JsonObject
            {
                ["team"] = s.Team,
                ["state"] = s.State,
                ["prior"] = s.Prior,
                ["waiting"] = new System.Text.Json.Nodes.JsonArray([.. s.Waiting.Select(w => (System.Text.Json.Nodes.JsonNode?)w)]),
            });
            Changes.Overview();
        };
        // Yawble Agent runs on Yawble Cloud only: hiring it is refused while this computer is not linked or not signed in.
        Bus.YawbleAgentNotReady = _yawbleAgent.NotReady;
        // Team data diagnostics and clean-up: the launcher's own sweep (it knows the launches going), else one over the run registry.
        Bus.ProfileCleanup = Launch.ProfileCleanup ?? new Yawble.Core.Sandboxing.RunProfileCleanup(new Yawble.Core.Sandboxing.DiskProfileFiles(),
            TimeProvider.System, (team, member) => Runs.ForMember(team, member) is not null, new Yawble.Core.Sandboxing.MemberRunFlags(), line => _log(line));
        // A Yawble Cloud call that goes through after the monthly usage limit ends yawble-agent's untimed holds.
        _yawbleAgent.CloudAvailableAgain = () => Bus.UsageAvailable(Yawble.Core.Policy.AgentClis.YawbleAgent);
        Layouts =new Yawble.Core.Ui.MemberLayouts(_dataDir,
            Yawble.Core.Launch.LaunchWiring.ResolveInstallDir(_host.InstallDir, _env) ?? AppContext.BaseDirectory,
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), agents: AgentResolver) { FolderOf = Bus.Repos is { } layoutRepos ? layoutRepos.FolderOf : null };
        // The app-private host Grok home and its keeper: the launcher's own when it is on, so there is one keeper per Grok
        // home. The host panes and the keeper run the person's own CLI by the absolute path detection found, never through PATH.
        _grokHome = Launch.GrokHome ?? Yawble.Core.Credentials.GrokHome.InDataDir(Layouts.AppDataRoot).EnsureCreated();
        var ownKeeper = Launch.Keeper is null
            ? OwnAsync(new Yawble.Core.Credentials.GrokKeeper(_grokHome, new Yawble.Core.Credentials.GrokKeeperOptions
            {
                GrokBinary = HostCliPath("grok") ?? "grok-not-installed",
                ResolveBinary = () => HostCliPath("grok"),
                Log = _log,
            }))
            : null;
        _grokKeeper = Launch.Keeper ?? ownKeeper!;
        // The keeper of the app-private Grok home is not started; runs use the host's own Grok sign-in.
        // Open interactive CLI: a session (a global run slot, then the CLI on a sandbox PTY). The echo fake only
        // with the fake-pty runner, or when the launcher is off on this machine, in a build with the test runners; a
        // Release core with the launcher off refuses it with the launcher's reason.
        Yawble.Core.Ui.IInteractiveSessions interactive = !_fakePty && Launch.Launcher is { } launcher
            ? new Yawble.Core.Ui.LauncherInteractiveSessions(new Yawble.Core.Launch.InteractiveSessions(Bus, launcher), Terminals)
#if YAWBLE_TEST_RUNNERS
            : new Yawble.Core.Ui.FakeInteractiveSessions(Terminals, Bus);
#else
            : new Yawble.Core.Ui.UnavailableInteractiveSessions(Launch.Problem);
#endif
        Window = new Yawble.Core.Ui.UiRpc(Bus, Policies, Layouts,
            new Yawble.Core.Ui.ModelCredentials(Credentials, _grokHome, _grokKeeper, yawbleAgent: _yawbleAgent),
            new Yawble.Core.Ui.HostPaneTerminals(Terminals, HostCliPath, _grokKeeper,
                name => Yawble.Core.Agents.HostCli.WrongAgent(Clis, name)),
            interactive,
            Terminals,
            Yawble.Core.Policy.RunMemoryBudget.MachineMemoryMb(),
            Runs.Stop,
            Skills,
            // The Monitor's step feed: what the members do, read from their runs' transcripts.
            new Yawble.Core.Monitor.StepFeed(_database),
            // The Monitor's code events: commits, merges and pushes the host recorded in the team repositories.
            new Yawble.Core.Monitor.CodeEvents(_database));
        // runs.processes: each going run's processes and memory.
        Window.RunProcesses = RunProcesses;
        // runs.cloudPace: the wait of the one Yawble Cloud call pacer.
        Window.CloudPacer = Launch.CloudPacer;
        // A Save refuses an integration no web API and no mailbox of that name exists for.
        Func<string, string, bool> scriptIntegrationExists = (team, name) => ScriptChecks.IntegrationExists(_database, team, name);
        Window.Scripts = new Yawble.Core.Ui.ScriptsRpc(Bus, ScriptStore, ScriptFolders, ScriptRunner, Events, ScriptProposals, ScriptTools, scriptIntegrationExists)
        {
            IntegrationNames = () => ScriptChecks.IntegrationNames(_database),
        };
        BindScriptServicesToBus(scriptIntegrationExists);
        // The guardrail check (runs a battery of escape attempts in a sandbox under a member's effective policy).
        // It rides on the launcher: the same layout, policy, per-run gateway and backend as the members' runs.
        // A member's check takes a global run slot through the bus, like a terminal session.
        Guardrail = GuardrailService.Create(Launch.Launcher, Launch.Problem, _database, line => _log($"guardrail: {line}"),
            GuardrailRunSlots.From(Bus));
        if (Guardrail.Problem is { } guardrailProblem) _log($"guardrail: the check is off: {guardrailProblem}");
        // The Agents dialog: the CLIs the person installed themselves, detected live on every call, and their Test (the
        // CLI's TUI in a sandbox under the global policy). The same detector feeds every launch.
        AgentTests = new Yawble.Core.Agents.AgentTestSessions(Launch.Launcher, Launch.Problem, Terminals, Clis, _log, AgentResolver)
        {
            YawbleAgentNotReady = _yawbleAgent.NotReady,
        };
    }

    /// <summary>
    /// Yawble Agent runs on Yawble Cloud only: an own endpoint and key an older app kept in the credential store (and its source
    /// switch) are deleted here, at start. Audited and logged by entry name, never the value; nothing on later starts.
    /// </summary>
    private void RemoveRetiredYawbleAgentKey()
    {
        IReadOnlyList<string> removed;
        try
        {
            removed = _yawbleAgent.RemoveRetiredOwnKey();
        }
        catch (Yawble.Core.Credentials.CredentialStoreException e)
        {
            _log($"credentials: Yawble Agent's retired own key could not be removed from the credential store: {e.Message}");
            return;
        }
        if (removed.Count == 0) return;
        var what = $"removed at start: Yawble Agent uses Yawble Cloud only ({string.Join(", ", removed)})";
        _log($"credentials: {what}");
        new Yawble.Core.Provenance.AuditLog(_database).Record(new Yawble.Core.Provenance.Actor(Yawble.Core.Provenance.Actor.Host, Yawble.Core.Provenance.Actor.LocalUser),
            "credentials.remove", new System.Text.Json.Nodes.JsonObject { ["which"] = "yawbleAgentKey" }, what);
    }

    /// <summary>
    /// The Concierge: the person's chats with an agent that knows every team; a turn is one headless run of the chosen CLI.
    /// Default agent: the saved one (Settings > Concierge) when it still resolves, else the first CLI that is installed and
    /// signed in here (Claude, Codex, Grok, Copilot, Yawble Agent).
    /// </summary>
    private void MakeConcierge()
    {
        // The Concierge's tools reach the window's operations; of ops.* only the doctor's list and fixes, a backup now (never a
        // restore) and the kernel memory status (never Run anyway). board.* and backlog.* go to the Board
        // (ConciergeService.Route), everything else to the window's UiRpc.
        var kernelMemoryRpc = _kernelMemoryRpc;
        ConciergeRoute = Yawble.Core.Concierge.ConciergeService.Route(
            (method, p, ct) => method == "ops.kernelMemory" ? kernelMemoryRpc.DispatchAsync(method, p, ct)
                : method is "ops.doctor" or "ops.doctorFix" or "ops.backupNow"
                ? (method == "ops.backupNow"
                    ? (_backupsForConcierge.OrNull ?? throw new RpcException("not_ready", "backups are still starting")).DispatchAsync(method, p, ct)
                    : (_doctorForConcierge.OrNull ?? throw new RpcException("not_ready", "the health check is still starting")).DispatchAsync(method, p, ct))
                : Window.DispatchAsync(method, p, ct),
            () => _boardForConcierge.OrNull);
        Concierge = new Yawble.Core.Concierge.ConciergeService(
            new Yawble.Core.Concierge.ConciergeStore(_database), Bus,
            LaunchHeadlessAsync,
            Runs, Events,
            ConciergeRoute,
            async ct =>
            {
                var found = await Clis.DetectAllAsync(ct);
                foreach (var id in new[] { "claude", "codex", "grok", "grok-unified", "copilot", "yawble-agent" }.Where(Yawble.Core.Policy.AgentClis.IsOffered))
                    if (found.FirstOrDefault(c => c.CliId == id) is { Found: true, SignIn.Status: Yawble.Core.Agents.SignInStatus.SignedIn }) return id;
                return "claude";
            },
            AgentResolver)
        {
            YawbleAgentNotReady = _yawbleAgent.NotReady,
            AvailableAgents = ct => Yawble.Core.Agents.AgentReadiness.ChoicesAsync(Clis, ct),
        };
        BindCodeConciergeToScripts();
        BindConciergeToBus();
    }

    /// <summary>The Cloud Link, the Connections, the integrations, and what waits for the person's answer in Needs you.</summary>
    private void MakeLinkAndIntegrations()
    {
        // The Cloud Link (optional): a remote viewer's calls go through the window's dispatcher, after RemoteAccess.
        Link = OwnAsync(new Yawble.Core.Link.CloudLink(_dataDir,
            (method, p, ct) => _dispatcherForLink.Value.DispatchAsAsync(Yawble.Core.Provenance.Actor.Current ?? Yawble.Core.Provenance.Actor.Window, method, p, ct), Events, _log));
        // Org actions: run bundles' steps and their rollback, with the undo journal kept beside org-actions.json.
        (OrgJournal, OrgAgentSteps) = (new Yawble.Core.Link.OrgUndoJournal(_dataDir, Link.Actions.Store, _log), new Yawble.Core.Link.YawbleAgentSteps(() => Yawble.Core.Agents.YawbleAgentPlatform.Current().TargetPath, () => Link.InstanceId));
        Link.Actions.SetHandler(Yawble.Core.Link.OrgActionKind.Run, new Yawble.Core.Link.OrgRunHandler(Link.Actions, Link, OrgJournal, OrgAgentSteps));
        Link.Actions.SetHandler(Yawble.Core.Link.OrgActionKind.Rollback, new Yawble.Core.Link.OrgRollbackHandler(Link.Actions, Link, OrgJournal, OrgAgentSteps));
        // yawble-agent's access comes from the linked site over the link, for this computer (the link's instance id).
        _yawbleAgent.CloudLink = () =>
        {
            var link = Link.Status();
            return Yawble.Core.Credentials.YawbleCloudLink.From(Text(link["url"]), Text(link["instanceId"]),
                Environment.MachineName);
        };
        _yawbleAgent.LinkOrgName = () => Text(Link.Status()["org"]);
        Link.AgentAccess = _yawbleAgent.Access;
        static string? Text(System.Text.Json.Nodes.JsonNode? node) =>
            node is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        _issuedKeys = new Yawble.Core.Credentials.FileIssuedKeyLedger(_dataDir);
        Connections = new Yawble.Core.Connections.ConnectionService(Credentials.Store, _database, log: line => _log(line), ledger: _issuedKeys);
        BindConnectionsToBackups();
        Integrations = OwnAsync(new Yawble.Core.Integrations.IntegrationService(_database, Bus,
            connections: Connections, browser: new Yawble.Core.Integrations.ShellBrowser(), redirect: () => new Yawble.Core.Integrations.LoopbackRedirectReceiver(),
            websites: WebsiteHost, log: line => _log(line)));
        BindIntegrationsToBus();
        // A team's secrets in a file export or a move: read from and written to this computer's own variable vault and Connections.
        Bus.UseSecretStores(TeamEnv, Connections, Integrations.TestOAuthTokenAsync);
        // A request a script run left waiting for the person when the app closed is withdrawn before any script calls: its run is gone.
        if (Integrations.WithdrawScriptAsks() is > 0 and var scriptAsksGone)
            _log($"integrations: {scriptAsksGone} request(s) of script runs that are gone were withdrawn");
        BindIntegrationsToScripts();
        // Network asks: a host a run's gateway refused (or an agent's request_host) waits for the person in Needs you; their answer
        // changes the policy through the policy store, with each member's layout for its checks.
        NetworkAsks = new Yawble.Core.Integrations.NetworkAskService(_database,
            new Yawble.Core.Integrations.StoreNetworkPolicy(Policies,
                async (memberId, ct) =>
                {
                    var everyone = await Bus.AllMemberRowsAsync(ct);
                    return Layouts.For(everyone.FirstOrDefault(m => m.Id == memberId) ?? throw new ArgumentException($"no member {memberId}"), everyone);
                },
                async ct => Layouts.Sample(await Bus.AllMemberRowsAsync(ct))),
            (team, member, text, causation, ct) => Bus.PersonTellAsync(team, member, text, causation, ct))
        {
            Resolve = (host, ct) => System.Net.Dns.GetHostAddressesAsync(host, ct),
            // A retry deliverable for the Manager carries retryOfCards in its first instruction's payload.
            RetryTell = (team, member, text, causation, extra, ct) => Bus.PersonTellAsync(team, member, text, causation, ct, extra),
        };
        BindNetworkAsksToBusAndGateway();
        // Host tool asks: a tool from the app's catalog an agent asked for (request_tool) waits for the person in Needs you; Install
        // runs the catalog's winget command in this process, as git.install does, and the launcher's detection checks it afterwards.
        ToolAsks = new Yawble.Core.Integrations.ToolAskService(_database,
            new Yawble.Core.Integrations.SystemToolHost(new Yawble.Core.Teams.SystemGitHost(), Layouts.AppDataRoot),
            (team, member, text, causation, ct) => Bus.PersonTellAsync(team, member, text, causation, ct));
        BindToolAsksToBus();
        // Folder asks: a folder an agent asked to read or write (request_folder), or the Concierge asked for (folder_request),
        // waits for the person in Needs you; an approval writes the member's loosen block, the team's folder list or the global
        // policy through the policy store. The same service adds to and removes from the team's folder list (Team settings > Folders).
        FolderAsks = new Yawble.Core.Integrations.FolderAskService(_database, Policies,
            async (memberId, ct) =>
            {
                var everyone = await Bus.AllMemberRowsAsync(ct);
                return Layouts.For(everyone.FirstOrDefault(m => m.Id == memberId) ?? throw new ArgumentException($"no member {memberId}"), everyone);
            },
            async (teamId, ct) =>
            {
                // Every other team's repositories (the person's checkouts, the extras) and documents folders.
                var folders = new List<string>();
                if (Bus.Repos is not { } repos) return folders;
                foreach (var t in await Bus.TeamsAsync(ct))
                {
                    if (t.Id == teamId) continue;
                    if (repos.RepoOf(t.Id) is { } main) folders.Add(main.Path);
                    folders.AddRange(repos.ExtrasOf(t.Id).Select(e => e.Path));
                    folders.Add(Path.Combine(repos.TeamRoot(t.Name), Yawble.Core.Teams.TeamDocuments.Folder));
                }
                return folders;
            },
            (team, member, text, causation, ct) => Bus.PersonTellAsync(team, member, text, causation, ct),
            canonicalize: Yawble.Core.Policy.HostPathCanonicalizer.Canonicalize);
        BindFolderAsksToBus();
        // The computer policy: policy bundles, the hello's version, the plan, and the file every Yawble Agent run reads.
        ComputerPolicy = Yawble.Core.Link.ComputerPolicy.Attach(Link, _dataDir, _log);
        PolicyView = new Yawble.Core.Link.PolicyView(ComputerPolicy);
        Window.ComputerPolicy = PolicyView;
        // The policy2 link messages: the release and the standing, the report of agents and what was applied. The lever
        // computer_policy.v2.enabled is off when YAWBLE_COMPUTER_POLICY_V2 is "0" or "false".
        var policy2 = new Yawble.Core.Link.PolicyLinkMessages(PolicyView, ComputerPolicy, _dataDir, () => Link.InstanceId)
        {
            EnabledNow = () => Environment.GetEnvironmentVariable("YAWBLE_COMPUTER_POLICY_V2") is not ("0" or "false"),
            Agents = async ct =>
            {
                var found = await Clis.DetectAllAsync(ct);
                return Enum.GetValues<Yawble.Core.Policy.AgentCli>().Where(Yawble.Core.Policy.AgentClis.IsOffered).Select(cli =>
                {
                    var id = Yawble.Core.Policy.AgentClis.Id(cli);
                    var d = found.FirstOrDefault(c => string.Equals(c.CliId, id, StringComparison.OrdinalIgnoreCase));
                    var models = d is { Found: true } ? Yawble.Core.Agents.ModelCatalog.Known(cli, PublishedModels.Current().Document).Select(m => new Yawble.Core.Link.ReportedModel(m, "known")).ToList() : [];
                    return new Yawble.Core.Link.ReportedAgent(id, d is { Found: true }, d?.Version, models);
                }).ToList();
            },
        };
        PolicyView.Updates = policy2;
        Link.PolicyLink = policy2;
        var beforeChanged = Link.Actions.Changed;
        Link.Actions.Changed = () =>
        {
            beforeChanged?.Invoke();
            _ = policy2.ChangedAsync();
        };
        Bus.PolicyDefaultAgent = () => PolicyView.Default() is { } d && PolicyView.IsModelAllowed(d.Agent, d.Model) ? d.Agent : null;
        Yawble.Core.Link.OrgActionsManagedBy.Attach(Link.Actions, ComputerPolicy);
        // An org agent.run gets the same policy file a member's Yawble Agent run does, written fresh before each launch.
        OrgAgentSteps.Environment = Yawble.Core.Link.YawbleAgentSteps.PolicyEnvironment(ComputerPolicy.AgentFile,
            Path.Combine(_dataDir, Yawble.Core.Link.YawbleAgentSteps.PolicyFileName), _log);
        if (Launch.Launcher is { } policyLauncher)
        {
            policyLauncher.YawbleAgentPolicy = ComputerPolicy.AgentFile;
            policyLauncher.YawbleAgentNoYolo = ComputerPolicy.NoYolo;
            policyLauncher.Policy = PolicyView;
        }
    }

    /// <summary>The computer policy applied on this computer (from the Cloud Link's policy bundles).</summary>
    public Yawble.Core.Link.ComputerPolicyStore ComputerPolicy { get; private set; } = null!;

    /// <summary>The policy as an overlay: what this computer may run and which settings are locked.</summary>
    public Yawble.Core.Link.PolicyView PolicyView { get; private set; } = null!;

    /// <summary>
    /// Host tasks: the programs a team may have run on this computer, outside any sandbox, under the person's approval pinned to what runs.
    /// The Concierge and a team's Manager ask the person for one (program_request); the Concierge and the companion run one by its name (host_task_run).
    /// Without team repositories there are none.
    /// </summary>
    private void MakeHostTasks()
    {
        // The "Ready on this computer" checklist asks this computer on each read: the agent CLIs as found now, the Connections
        // by name (no secret is read) and the folders by the team's bindings. The host programs ask the same probe.
        var connections = Connections;
        var database = _database;
        var probe = new Yawble.Core.Teams.DependencyProbe(
            detectedCli: cli => Clis.DetectOneAsync(cli, CancellationToken.None).GetAwaiter().GetResult(),
            connectionExists: (_, name) => connections.Index().Any(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)),
            connectionState: (_, name, fields) => Yawble.Core.Teams.ConnectionReadiness.Of(connections, name, fields),
            connectionConfirmed: (_, name) => connections.Index().FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)) is { } e && connections.IsConfirmed(e.Id),
            bindingPath: (teamId, binding) =>
            {
                using var c = Yawble.Core.Storage.Db.OpenReadOnly(database);
                return Yawble.Core.Teams.TeamBindings.HostPath(c, teamId, Yawble.Core.Teams.TeamBindings.TeamFolder, binding);
            },
            agents: AgentResolver);
        Bus.ReadyChecklist.Probe = probe;
        // The import and move previews and starts check a team arriving here with the same probe.
        Bus.DependencyProbe = probe;
        if (Bus.Repos is not { } taskRepos)
        {
            BindHostTasksToScripts(null);
            return;
        }
        HostTaskService? hostTasks = null;
        ReleaseSetupChecklist? releaseChecklist = null;
        Func<long, string, TaskRepoInfo?> repoOf = (teamId, name) => name == "main"
            ? taskRepos.RepoOf(teamId) is { } main ? new TaskRepoInfo(main.Path, main.BaseBranch) : null
            : taskRepos.ExtrasOf(teamId).FirstOrDefault(e => e.Name == name) is { } extra ? new TaskRepoInfo(extra.Path, extra.BaseBranch) : null;
        hostTasks = new HostTaskService(_database, taskRepos.Git, repoOf,
            teamId => new Yawble.Core.Teams.TeamDocuments(taskRepos).Root(hostTasks!.Store.TeamName(teamId) ?? throw new InvalidOperationException("no such team")),
            async wake =>
            {
                // The release setup check's own runs update its checklist in Needs you; nobody is told.
                if (releaseChecklist?.OnWake(wake) == true) return;
                // A run a script asked for is read by the script's own call: its member is never told (a tell would start the script).
                if (ScriptStore.OfQualifiedMember(wake.Member) is { } scriptUse)
                {
                    // The release watcher's run that failed for a setup reason puts the release setup checklist in Needs you.
                    if (releaseChecklist is not null && (string.Equals(scriptUse.Name, ReleaseSetupChecklist.WatcherScript, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(scriptUse.Key, ReleaseSetupChecklist.WatcherScript, StringComparison.OrdinalIgnoreCase)))
                    {
                        try { await releaseChecklist.OnWatcherRunAsync(wake, wake.Run?.TaskId is { } taskId ? hostTasks!.Store.TaskById(taskId)?.Def : null); }
                        catch (Exception e) when (e is not OutOfMemoryException) { _log($"tasks: the release setup checklist was not updated: {e.Message}"); }
                    }
                    return;
                }
                // A run the Concierge asked for ends as an Update in its chat (a companion client's: nowhere, it checks the status).
                if (Concierge.TryPostTaskUpdate(wake, hostTasks!.Store.TeamName(wake.TeamId) ?? $"team {wake.TeamId}")) return;
                var slash = wake.Member.IndexOf('/');
                await Bus.PersonTellAsync(wake.Member[..slash], wake.Member[(slash + 1)..], wake.Text, wake.CausationSeq);
            },
            log: line => _log($"tasks: {line}"), connections: Connections, teamKeyOf: teamId => Bus.KeysOfTeam(teamId).FirstOrDefault(), appDataRoot: taskRepos.AppDataRoot)
        {
            // Where a program may be asked to run: the team's repositories, its documents folder and the folders on its list.
            ShimDir = Path.Combine(_dataDir, "program-shims"),
            RepoNamesOf = teamId => new[] { "main" }.Concat(taskRepos.ExtrasOf(teamId).Select(e => e.Name)).ToList(),
            TeamFoldersOf = teamId => hostTasks!.Store.TeamName(teamId) is { } teamName
                ? [Path.Combine(taskRepos.TeamRoot(teamName), Yawble.Core.Teams.TeamDocuments.Folder), .. Policies.TeamFolders(teamId).Select(f => f.Path)]
                : [],
        };
        hostTasks.Probe = probe;
        // A program on the checklist is open while it waits for a dependency; a program that is gone is done.
        Bus.ReadyChecklist.WaitingOf = (teamId, name) => hostTasks.Store.Task(teamId, name) is { } waitingTask ? hostTasks.WaitingFor(waitingTask) : null;
        // The release setup checklist: the team's release-<platform>-check host task, run as any program (the person's approval).
        releaseChecklist = new ReleaseSetupChecklist(new HostTaskReleaseCheckHost(hostTasks, taskRepos.Git, repoOf,
            async (name, ct) => Yawble.Core.Bus.TeamNames.Find(await Bus.TeamsAsync(ct), t => t.Name, name)?.Id,
            (teamId, team, path, baseBranch, ct) => taskRepos.CheckoutUpdateAsync(teamId, team, path, baseBranch, ct)));
        Bus.ReleaseChecklist = releaseChecklist;
        var interrupted = hostTasks.Recover();
        if (interrupted > 0) _log($"tasks: {interrupted} run(s) were cut off when the app last closed; marked interrupted");
        // Runs that were queued when the app closed did not run (the queue is not resumed): each asker is told.
        _ = Task.Run(hostTasks.WakeLeftQueuedAsync);
        // A team's drain stops a going host task by its run, and flushes the team's bundles once nothing works.
        Bus.StopHostRun = runId => hostTasks.StopAsync(runId);
        Bus.FlushTeam = teamId => hostTasks.Store.TeamName(teamId) is { } flushName
            ? taskRepos.FlushSharedAsync(teamId, flushName)
            : Task.CompletedTask;
        BindHostTasksToIntegrations(new HostTaskRpc(hostTasks,
            teamId => new[] { "main" }.Concat(taskRepos.ExtrasOf(teamId).Select(e => e.Name)).ToList(),
            teamId => Bus.KeysOfTeam(teamId)));
        // A request a script run left waiting when the app closed is withdrawn before any script asks: its run is gone.
        var scriptHostTasks = new HostTaskScriptRuns(hostTasks, ScriptStore);
        var leftOver = scriptHostTasks.WithdrawLeftOver();
        if (leftOver > 0) _log($"tasks: {leftOver} request(s) of script runs that are gone were withdrawn");
        BindHostTasksToScripts(scriptHostTasks);
        WatchGoneRequests(hostTasks);
    }

    /// <summary>
    /// A request that waited for the person when the app last ran and is gone now: its asker's deliverable is told, so it asks again.
    /// The list of waiting requests is kept in a file, written at start, at close and every few minutes.
    /// </summary>
    private void WatchGoneRequests(HostTaskService hostTasks)
    {
        var network = NetworkAsks;
        var tools = ToolAsks;
        IReadOnlyList<Yawble.Core.Integrations.PendingRequest> Net(bool all) => [.. network.Asks(pendingOnly: !all).Where(a => a.Deliverable is > 0)
            .Select(a => new Yawble.Core.Integrations.PendingRequest("network request", a.Id, a.Team, a.MemberName, a.Deliverable!.Value, a.Host))];
        IReadOnlyList<Yawble.Core.Integrations.PendingRequest> Tool(bool all) => [.. tools.Asks(openOnly: !all).Where(a => a.Deliverable is > 0)
            .Select(a => new Yawble.Core.Integrations.PendingRequest("tool request", a.Id, a.Team, a.Member[(a.Member.IndexOf('/') + 1)..], a.Deliverable!.Value, a.Tool))];
        IReadOnlyList<Yawble.Core.Integrations.PendingRequest> HostT(bool all) => [.. (all ? hostTasks.Store.AllAsks() : hostTasks.Store.PendingAsks()).Where(a => a.Deliverable > 0)
            .Select(a => new Yawble.Core.Integrations.PendingRequest("task request", a.Id, hostTasks.Store.TeamName(a.TeamId) ?? "", a.Member[(a.Member.IndexOf('/') + 1)..], a.Deliverable, a.TaskName))];
        var gone = new Yawble.Core.Integrations.RestartGoneRequests(Path.Combine(_dataDir, "pending-requests.json"),
            () => [.. Net(false), .. Tool(false), .. HostT(false)], () => [.. Net(true), .. Tool(true), .. HostT(true)],
            (team, member, text, deliverable, ct) => Bus.PersonTellAsync(team, member, text, deliverable, ct));
        _ = Task.Run(async () =>
        {
            try { if (await gone.CheckAsync() is > 0 and var told) _log($"requests: {told} request(s) gone since the app last ran; their askers were told"); }
            catch (Exception e) { _log($"requests: restart check failed: {e.Message}"); }
        });
        var timer = new System.Threading.Timer(_ => gone.Save(), null, TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(3));
        _owned.Add(("RestartGoneRequests", () => { timer.Dispose(); gone.Save(); return ValueTask.CompletedTask; }));
    }

    /// <summary>The Board: every team's cards in four lanes (kept in step with the bus) and the person's backlog.</summary>
    private void MakeBoard()
    {
        Board = new Yawble.Core.Board.BoardService(new Yawble.Core.Board.BoardStore(_database), Bus,
            line => _log($"board: {line}")) { DataDir = _dataDir };
        BindBoardToBus();
        // deliverable_digest reads the runs' transcripts.
        var digestTranscripts = new Yawble.Core.Transcripts.TranscriptStore(_dataDir, _database);
        Bus.TranscriptOf = digestTranscripts.Read;
    }

    /// <summary>Custom agents and the agent/model change log (rows are written by the stores that change things; local only).</summary>
    private void MakeAgentProfiles()
    {
        AgentDefaults = Launch.AgentDefaults ?? new Yawble.Core.Agents.AgentDefaultsStore(_database);
        // The person's own CLI settings (read only): the model a member with none and no agent default runs with, and one picker source.
        _cliModelSettings = Launch.ModelSettings ?? Yawble.Core.Agents.CliModelSettings.ForThisComputer();
        AgentChangeLog = new Yawble.Core.Agents.Profiles.AgentChangeLog(_database, null, (agent, model) => _profilesForChangeLog.Value.ResolveModel(agent, model),
            agent => _profilesForChangeLog.Value.CliOf(agent) is { } changedCli && _cliModelSettings.DefaultModel(changedCli) is { } fromSettings
                ? (fromSettings, $"model from your {Yawble.Core.Policy.AgentClis.DisplayName(changedCli)} settings") : null);
        AgentProfiles = new Yawble.Core.Agents.Profiles.AgentProfileStore(_database, AgentChangeLog, new Yawble.Core.Agents.Profiles.SqliteAgentUsage(_database), defaults: AgentDefaults);
        BindProfilesToChangeLog();
        Bus.AgentChanges = AgentChangeLog;
        // A member refused again and again for its bus write rate, and a team's documents folder over its limits, each get an audit line.
        Bus.Audit = new Yawble.Core.Provenance.AuditLog(_database);
        // The member panes' agent pill: the model each member runs (set, the agent's default, or the one its last run used).
        Window.Models = new Yawble.Core.Agents.MemberModels(_database, AgentResolver, AgentDefaults, _cliModelSettings);
        _agentProfileRpc = new Yawble.Core.Agents.Profiles.AgentProfileRpc(AgentProfiles, AgentChangeLog);
        BindBoardToConcierge();
        BindActionsToConcierge();
    }

    /// <summary>Updates to the app, the logs, and the doctor.</summary>
    private void MakeUpkeep()
    {
        // Updates to the app itself, from GitHub Releases; installed from the window on Windows, and on Linux over an install.sh
        // install the person may change (LinuxSelfUpdate), and on macOS over a Yawble.app in Applications the person may
        // change (MacSelfUpdate), its zip verified in a staging folder first (MacBundleCheck).
        var linuxSelfUpdate = OperatingSystem.IsLinux() && Yawble.Core.Updates.LinuxSelfUpdate.InstallFolder(AppContext.BaseDirectory) is not null;
        var macTarget = OperatingSystem.IsMacOS() ? Yawble.Core.Updates.MacSelfUpdate.ForThisApp(AppContext.BaseDirectory) : null;
        // A development run (the shell not packaged: scripts/run-dev.cmd) is updated by building its source again: it
        // checks for releases but downloads and installs none.
        var devRun = Yawble.Core.Updates.UpdateService.IsDevRun(Environment.GetEnvironmentVariable(Yawble.Core.Updates.UpdateService.DevRunVariable));
        var updateHttp = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        updateHttp.DefaultRequestHeaders.UserAgent.ParseAdd("Yawble-Updater/1");
        Yawble.Core.Updates.IInstallerCheck updateCheck = OperatingSystem.IsLinux() ? new Yawble.Core.Updates.LinuxTarballCheck()
            : OperatingSystem.IsMacOS() ? new Yawble.Core.Updates.MacBundleCheck(Path.Combine(_dataDir, "updates", "mac-staging"), macTarget?.App, new Yawble.Core.Updates.MacSystemTools())
            : new Yawble.Core.Updates.AuthenticodeCheck();
        Updates = new Yawble.Core.Updates.UpdateService(_dataDir, _database, CoreInfo.Version,
            new Yawble.Core.Updates.GitHubReleaseFeed(updateHttp),
            updateCheck,
            canInstall: !devRun && (OperatingSystem.IsWindows() || linuxSelfUpdate || macTarget?.App is not null),
            // macOS: the running app's architecture (an x64 app under Rosetta updates to the x64 zip).
            arch: (OperatingSystem.IsMacOS() ? System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture : System.Runtime.InteropServices.RuntimeInformation.OSArchitecture)
                == System.Runtime.InteropServices.Architecture.Arm64 ? "arm64" : "x64",
            log: _log, managed: Yawble.Core.Updates.UpdatePolicy.Managed, os: OperatingSystem.IsLinux() ? "linux" : OperatingSystem.IsMacOS() ? "mac" : "win",
            // Linux has no signed installer, so its checksum file is signed instead; macOS's SHA256SUMS-mac is signed with the same key.
            sumsKeys: OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() ? Yawble.Core.Updates.ReleaseSignature.PinnedKeys : null,
            installProblem: devRun ? Yawble.Core.Updates.UpdateService.DevRunProblem : macTarget?.Problem);
        AutoRestart = new Yawble.Core.Updates.AutoRestart(Updates, _database, log: _log);
        // Every log, for the Logs dialog, its pruning and the daily retention sweep.
        Logs = new Yawble.Core.Logs.LogService(_dataDir, _database, log: _log);
        // Every deleted Concierge chat is recorded: to the cloud when attached (kept in a file until it answers), else one audit line.
        var chatDeletions = new Yawble.Core.Concierge.ChatDeletionRecorder(Path.Combine(_dataDir, "chat-deletions-queue.json"),
            () => Link.IsAttached,
            (d, ct) => Yawble.Core.Concierge.ChatDeletionRecorder.PostAsync(_chatDeletionHttp, Link.MoveEndpoint, d, ct),
            d => new Yawble.Core.Provenance.AuditLog(_database).Record(new Yawble.Core.Provenance.Actor(d.Via, d.Who),
                "concierge.chatDeleted", new System.Text.Json.Nodes.JsonObject { ["conversationId"] = d.ChatId },
                $"deleted chat \"{d.TitleShown}\" on {d.Computer}"));
        Concierge.Deletions = chatDeletions;
        Link.ChatDeletions = chatDeletions;
        Logs.ChatsPruned = (id, title) => _ = chatDeletions.RecordAsync(id, title, "retention", Yawble.Core.Provenance.Actor.Host);
        // logs.tail: new entries pushed to who tails them (the Diagnostics log as written, the activity log while a tail is open).
        _logTail = new Yawble.Core.Logs.LogTail(Events, since => Logs.TailSince(since));
        BindLogTailToDiagnostics();
        // The doctor. Backups come from the BackupService lister.
        // Connections: read through ConnectionService.Index (no secret). Orphan secrets are offered only for keys this data folder's
        // issued-keys ledger recorded (the OS store is shared by every data folder), and only from a store that is a credential index.
        var logFolders = new[] { Path.Combine(_dataDir, "logs"), Path.Combine(_dataDir, "transcripts") };
        Doctor = new Yawble.Core.Ops.DoctorService(
            new Yawble.Core.Ops.DoctorHostSystem(_dataDir, () => _host.AppliedMigrations, Launch.Problem, Guardrail, Link.Status, logFolders, Launch.GatewayProbe),
            backups: new BackupListerAdapter(_host.Backups), Clis, new Yawble.Core.Ops.ConnectionSourceAdapter(Connections),
            Credentials.Store as Yawble.Core.Ops.ICredentialIndex,
            new Yawble.Core.Ops.DoctorHostTeams(Bus, _database, globalWallSec: () => Policies.GetGlobal().Compute.WallTimeoutSec),
            ledger: _issuedKeys, git: Git, runLeftovers: RunProcesses, kernelMemory: KernelMemory, yawbleAgent: _yawbleAgent,
            usageHolds: ct => Bus.UsageHoldsAsync(false, ct));
        _doctorRpc = new Yawble.Core.Ops.DoctorRpc(Doctor);
        _backupRpc = new BackupRpc(_host.Backups);
        BindDoctorAndBackupsToConcierge();
    }

    /// <summary>
    /// yawble-companion (Companion/): a paired external client (Claude Code) calls the Concierge's own tools through a
    /// route that is the Concierge's plus the backups' list and a restore the person approved in the window (BackupRpc refuses
    /// any other). Its actions are the Concierge's own (so its tools audit themselves), with the companion's own confirmation book.
    /// </summary>
    private void MakeCompanion()
    {
        var companionRoute = Yawble.Core.Companion.CompanionHost.Route(ConciergeRoute, _backupRpc.DispatchAsync, () => Link.Status());
        // Disposed on the way out (after the endpoints): an approved run still under way is cancelled and ends Failed, audited.
        Companion = OwnAsync(new Yawble.Core.Companion.CompanionService(Bus, new Yawble.Core.Concierge.ConciergeStore(_database), companionRoute,
            (turn, book) => Concierge.Actions?.ForTurn(turn, book),
            new Yawble.Core.Companion.CompanionClientStore(_database), new Yawble.Core.Provenance.AuditLog(_database), Events));
        // request_cancel takes a queued program run the client asked for out of the queue.
        Companion.HostTasks = Integrations.HostTasks?.Service;
        CompanionBinary = Yawble.Core.Companion.CompanionHost.BinaryPathFor(
            Yawble.Core.Launch.LaunchWiring.ResolveInstallDir(_host.InstallDir, _env));
        // The home (YAWBLE_HOME or the default) is resolved inside CompanionHost: a malformed one is said in companion.status, never thrown.
        _companionStarting = Yawble.Core.Companion.CompanionHost.Off(_env, CompanionBinary, "yawble-companion is still starting");
        // The Concierge's own requests for approval (a merge, a delete): answered in the window with one click, beside the
        // companion clients' requests, at this computer only.
        Approvals = Own(new Yawble.Core.Concierge.ConciergeApprovals(Yawble.Core.Concierge.ConciergeActions.Shared));
        BindApprovalsToConcierge();
        // The control endpoint opens after the window's (BindCompanionHost): until then the status says it is starting.
        _companionRpc = new Yawble.Core.Companion.CompanionRpc(Companion, () => (_companionHost.OrNull ?? _companionStarting).Status(), Approvals);
        BindNeedsYouToWindow();
    }

    /// <summary>The public model catalog: fetched every 6 hours (Program runs it), read from disk or the built-in copy by the pickers.</summary>
    public Yawble.Core.Agents.CatalogRefresher PublishedModels => _publishedModels ??= new(
        new Yawble.Core.Agents.CatalogStore(Path.Combine(_dataDir, "catalog")), new Yawble.Core.Agents.CatalogClient(log: line => _log(line)), log: line => _log(line));
    private Yawble.Core.Agents.CatalogRefresher? _publishedModels;

    /// <summary>The window's dispatcher and the last services it answers with.</summary>
    private void MakeDispatcher()
    {
        // The pickers' lists: the CLI's own listing, the person's CLI settings, the models runs used, the public model catalog.
        var catalog = new Yawble.Core.Agents.ModelCatalog(
            new Yawble.Core.Agents.CliModelListing(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), _env,
                new Yawble.Core.Agents.RealCliProcessRunner(), cli => HostCliPath(Yawble.Core.Policy.AgentClis.Id(cli)), Launch.GrokModelsOutput,
                seen: Launch.ModelsSeen),
            _cliModelSettings, new Yawble.Core.Agents.SqliteModelsUsed(_database),
            // Yawble Agent's CLI here may not be signed in: the linked site's model list, with the gateway's own upstream and access.
            cloud: new Yawble.Core.Agents.YawbleCloudModels(_yawbleAgent.Resolve, log: line => _log(line)),
            published: () => PublishedModels.Current().Document);
        PublishedModels.Changed += catalog.Forget;
        Concierge.ModelOffered = async (cli, model, ct) => Yawble.Core.Agents.ModelCatalog.IsOffered(await catalog.ListAsync(cli, false, ct), model, cli);
        // A run whose stored model the agent no longer offers runs on the agent's default (the same list as the pickers').
        if (Launch.Launcher is { } launcher) launcher.OfferedModels = catalog.OfferedAsync;
        // Command line, default model, run records, versions and updates for Settings > Agents and Member settings.
        _agentInfoRpc = Launch.Launcher is null ? null : new Yawble.Core.Agents.AgentInfoRpc(Launch.Launcher, AgentDefaults, catalog, Clis,
            new Yawble.Core.Launch.RunRecordStore(_database), _memberDirectory, new Yawble.Core.Agents.WindowsUpdateTerminal(), AgentResolver, AgentChangeLog,
            // yawble-agent is installed and updated here, from Yawble Cloud's release list (SHA-256 checked).
            new Yawble.Core.Agents.YawbleAgentInstaller())
        { PolicyOf = () => PolicyView };
        // The read-only code browser of members' clones (watched while a member runs or a Code dialog is open on it).
        CodeBrowser = OwnAsync(new Yawble.CodeBrowser.CodeBrowserService(new Yawble.Core.Code.CodeHost(Bus, Runs, Events, Policies)));
        CodeBrowser.Start();
        // The cloud org dashboard: org.summary from what the app already tracks (never tokens, cost or usage), pushed as
        // org.summaryChanged while a viewer watches; a Cloud Link viewer who leaves is unwatched.
        OrgSummary = OwnAsync(new Yawble.Core.Link.OrgSummaryService(
            new Yawble.Core.Link.AppOrgSummarySource(Bus, new Yawble.Core.Board.BoardStore(_database), Integrations, NetworkAsks, ToolAsks, Logs,
                () => Link.InstanceName, new DateTimeOffset(System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime(), TimeSpan.Zero)),
            Events, log: _log));
        OrgSummary.Start();
        // Files sent in pieces by a remote view wait here for the call they are for: a folder of the data folder, outside
        // every team's and member's folders.
        Uploads = new Yawble.Core.Uploads.UploadStore(Path.Combine(_dataDir, "uploads"));
        Dispatcher = new RpcDispatcher(new SandboxPlatformInfo(), () => _host.AppliedMigrations, Runs, Guardrail, Window, _host.HostChecks,
            scheduler: Bus.SchedulerSnapshotAsync, stopQueued: Bus.StopMemberAsync, agents: new Yawble.Core.Agents.GatewaySignInOverlay(Clis, Launch.GrokSignIn,
                yawbleAgent: _yawbleAgent), agentTests: AgentTests, link: Link, concierge: Concierge, board: Board,
            audit: new Yawble.Core.Provenance.AuditLog(_database), integrations: Integrations,
            doctor: _doctorRpc, backups: _backupRpc, agentProfiles: _agentProfileRpc, agentInfo: _agentInfoRpc, companion: _companionRpc,
            code: new Yawble.Core.Code.CodeBrowserRpc(CodeBrowser), git: new Yawble.Core.Teams.GitRpc(Git), logs: new Yawble.Core.Logs.LogRpc(Logs, _logTail),
            updates: new Yawble.Core.Updates.UpdateRpc(Updates, AutoRestart), networkAsks: NetworkAsks, toolAsks: ToolAsks, orgSummary: OrgSummary,
            folderAsks: FolderAsks, uploads: new Yawble.Core.Uploads.UploadRpc(Uploads), kernelMemory: _kernelMemoryRpc);
        BindDispatcherToLink();
    }

    /// <summary>
    /// The health checks, once now and then every 15 minutes: "Needs You" counts the failing ones. The first run goes on
    /// beside the rest of the composition.
    /// </summary>
    private void StartPeriodicDoctor()
    {
        var doctorService = Doctor;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                try { await doctorService.RunAsync(CancellationToken.None); }
                catch (Exception e)
                {
                    // which check was running, the exception and its message.
                    Yawble.Core.Logs.Diag.Error("doctor", $"doctor: the periodic check failed: {e.GetType().Name}: {e.Message}",
                        ("check", doctorService.RunningCheck), ("exception", e.GetType().Name));
                }
                await Task.Delay(TimeSpan.FromMinutes(15));
            }
        });
    }

    // ---------------------------------------------------------------- cycles: each service of a pair needs the other

#if YAWBLE_TEST_RUNNERS
    /// <summary>The fake-pty runner is given to the bus when the bus starts, and asks the bus which CLI a member runs.</summary>
    private void BindBusToFakePtyRunner() => _busForFakePty.Bind(Bus);
#endif

    /// <summary>
    /// The bus hands a script member's runs to the script runner (through the dispatch runner it was started with) and asks
    /// it about script members; the script runner decides, tells and takes the heavy-work lease through the bus.
    /// </summary>
    private void BindScriptRunnerToBus()
    {
        _scriptRunnerForBus.Bind(ScriptRunner);
        Bus.ScriptMembers = ScriptRunner;
        // A script run of a team in progress keeps its deliverables from counting as stalled.
        var scriptStore = ScriptStore;
        var cardStore = new Yawble.Core.Board.BoardStore(_database);
        // Only a card In Progress is work in motion: a card waiting on the person (the Manager's own blocked card) is not,
        // and a card in To Do that was told to a member is a pending instruction the bus counts itself.
        Bus.HasOpenCard = d => cardStore.CardsOfDeliverable(d).Any(c => c.Lane == Yawble.Core.Board.Lanes.InProgress);
        Bus.CardIsDone = card => cardStore.Card(card) is { } c && c.Lane == Yawble.Core.Board.Lanes.Done;
        Bus.ScriptRunGoing = teamId => scriptStore.RunningRuns().Any(r => r.TeamId == teamId);
        // A team's drain waits for its going script runs, and the person may stop them.
        Bus.ScriptRunsOf = teamId => [.. scriptStore.RunningRuns().Where(r => r.TeamId == teamId)
            .Select(r => $"script {scriptStore.Use(r.UseId)?.Name ?? $"run {r.Id}"}")];
        var scriptRunner = ScriptRunner;
        Bus.StopScriptRuns = teamId =>
        {
            foreach (var run in scriptStore.RunningRuns().Where(r => r.TeamId == teamId).ToList()) scriptRunner.Stop(run.Id);
        };
        Bus.ScriptRunIdsOf = teamId => [.. scriptStore.RunningRuns().Where(r => r.TeamId == teamId).Select(r => r.Id)];
        Bus.StopScriptRun = scriptRunner.Stop;
    }

    /// <summary>The agents' script tools run scripts through the script runner, which works through the bus.</summary>
    private void BindScriptToolsToBus() => Bus.Scripts = ScriptTools;

    /// <summary>The Concierge's and a paired program's script tools work on the same scripts as the window, with the same check.</summary>
    private void BindScriptServicesToBus(Func<string, string, bool> scriptIntegrationExists) =>
        Bus.ScriptServices = new ScriptServices(ScriptStore, ScriptFolders, ScriptRunner, scriptIntegrationExists)
        {
            // While a turn of a script's code concierge runs, the working files are that turn's: script_write is refused.
            CodeConciergeWorking = id => Window.Scripts?.Code?.IsWorking(id) == true,
        };

    /// <summary>
    /// The code concierge: a script's chat with an agent that edits a copy of its working files. A turn is one headless run
    /// through the same launcher, as a member of the Concierge's pseudo-team, with one Yawble tool on its own bus endpoint:
    /// a Test run of its copy as the team the designer runs the script as. Its default agent is the Concierge's, and the
    /// Concierge's tools reach the window's scripts.
    /// </summary>
    private void BindCodeConciergeToScripts()
    {
        if (Window.Scripts is { } scriptsRpc)
            scriptsRpc.Code = new ScriptCodeConcierge(ScriptStore, new ScriptCodeStore(_database), ScriptFolders,
                LaunchHeadlessAsync,
                Runs, Events,
                Bus.Repos is { } codeRepos ? member => codeRepos.MemberRoot(Yawble.Core.Concierge.ConciergeService.Team, member) : null,
                Concierge.DefaultAgentAsync,
                () => Skills.OfferedToConcierge().FirstOrDefault(s => s.Name == "scripts")?.Body ?? "")
            { AgentResolver = AgentResolver, DebugOf = ScriptRunner.DebugOfScript, Runner = ScriptRunner, YawbleAgentNotReady = _yawbleAgent.NotReady };
        // A script's Explain words: one reply of the script's chat agent over its saved files, no tools.
        if (Window.Scripts is { Code: { } code } scripts)
            scripts.Explain = new ScriptExplain(ScriptStore, ScriptFolders, _database, code.ReplyAsync, Events)
            {
                HostsOf = integrations => ScriptExplain.IntegrationHosts(_database, integrations),
            };
    }

    /// <summary>The Concierge reads and changes the teams through the bus; the bus asks the Concierge for names and posts through it.</summary>
    private void BindConciergeToBus()
    {
        // Settings > Teams' Generate: one headless run of the Concierge's default agent with no Yawble tools.
        Bus.NameGenerator = Concierge.GenerateNamesAsync;
        // A deliverable that waits on the person's answer and will expire tomorrow is posted once as a Concierge Update.
        Bus.ExpiryWarned = w => Concierge.PostAppUpdate(w.TeamId, w.Team, w.Text, "expiring");
        // Every question an agent raises is posted once as a Concierge Update: by a watch that covers it, else here.
        Bus.DecisionRaised = d => Concierge.PostDecisionUpdate(d);
    }

    /// <summary>The integrations call and ask through the bus; the bus's tools reach the integrations.</summary>
    private void BindIntegrationsToBus() => Bus.Integrations = Integrations;

    /// <summary>Script runs waiting on an integration call go on: the script runner is made before the integrations, which need the bus it is bound to.</summary>
    private void BindIntegrationsToScripts() => _integrationsReady.TrySetResult(Integrations);

    /// <summary>
    /// The network asks tell a member through the bus; the bus's request_host reaches them, and every run's gateway
    /// (the launcher's, made before the bus) reports a refused host to them.
    /// </summary>
    private void BindNetworkAsksToBusAndGateway()
    {
        Bus.NetworkAsks = NetworkAsks;
        Launch.HostRefusals = NetworkAsks;
    }

    /// <summary>The tool asks tell a member through the bus; the bus's request_tool reaches them.</summary>
    private void BindToolAsksToBus() => Bus.ToolAsks = ToolAsks;

    /// <summary>The folder asks tell a member through the bus; the bus's request_folder reaches them.</summary>
    private void BindFolderAsksToBus() => Bus.FolderAsks = FolderAsks;

    /// <summary>
    /// The host tasks wake the Concierge and the bus, which reach them through the integrations' calls: the window's and
    /// the agents' host task calls, and the Concierge's (given to its actions by <see cref="BindActionsToConcierge"/>).
    /// </summary>
    private void BindHostTasksToIntegrations(HostTaskRpc hostTasks)
    {
        Integrations.HostTasks = hostTasks;
        _conciergeHostTasks = new Yawble.Core.Concierge.ConciergeHostTasks(Integrations.HostTasks);
    }

    /// <summary>A script's hostTask call, waiting since before the host tasks exist, goes on (null: there are none on this computer).</summary>
    private void BindHostTasksToScripts(IScriptHostTasks? scriptHostTasks) => _scriptHostTasksReady.SetResult(scriptHostTasks);

    /// <summary>The Board keeps its cards in step with the bus; the bus's board tools reach the Board.</summary>
    private void BindBoardToBus() => Bus.Board = Board;

    /// <summary>The change log names an agent's model through the profile store, which writes its changes to the log.</summary>
    private void BindProfilesToChangeLog() => _profilesForChangeLog.Bind(AgentProfiles);

    /// <summary>The Concierge's backlog and board tools reach the Board through its route, made with the Concierge before the Board.</summary>
    private void BindBoardToConcierge() => _boardForConcierge.Bind(Board.DispatchAsync);

    /// <summary>
    /// The Concierge's action tools (a merge, a delete, a host task), which call back through the Concierge's own route.
    /// Without team repositories there are none.
    /// </summary>
    private void BindActionsToConcierge()
    {
        if (Bus.Repos is { } actionRepos)
            Concierge.Actions = Yawble.Core.Concierge.ConciergeActions.ForApp(Bus, actionRepos, ConciergeRoute, ConciergeRoute,
                new Yawble.Core.Provenance.AuditLog(_database));
        if (Concierge.Actions is not { } conciergeActions) return;
        conciergeActions.HostTasks = _conciergeHostTasks;
        // The release computer setup's last step: the release setup checklist's check (the team's release-<platform>-check,
        // its checklist posted in Needs you). Read when the step runs: MakeHostTasks makes the checklist.
        conciergeActions.ReleaseCheck = (team, platform, ct) =>
            (Bus.ReleaseChecklist ?? throw new InvalidOperationException("the release setup checklist is not available: the app has no host tasks"))
                .RunCheckAsync(team, platform, ct);
    }

    /// <summary>The Concierge's route answers ops.doctor, ops.doctorFix and ops.backupNow with services made after the Concierge.</summary>
    private void BindDoctorAndBackupsToConcierge()
    {
        _doctorForConcierge.Bind(_doctorRpc);
        _backupsForConcierge.Bind(_backupRpc);
    }

    /// <summary>The Concierge's actions make the requests for the person's click; an approved one runs in the Concierge's chat.</summary>
    private void BindApprovalsToConcierge() => Concierge.Attach(Approvals);

    /// <summary>
    /// "Needs You" counts the failing checks and the pairings and requests waiting for the person: the window's overview
    /// reads services that stand on the window's own operations. The Concierge's requests for approval (alerts of kind
    /// "action") are counted and listed for the window and for Cloud Link viewers alike; a companion client's are the window's.
    /// </summary>
    private void BindNeedsYouToWindow()
    {
        var doctorService = Doctor;
        var conciergeApprovals = Approvals;
        var kernelMemory = KernelMemory;
        // The kernel memory watchdog's items (warn once per core process; hold with Run anyway) for every viewer.
        Window.ExtraNeedsYou = Yawble.Core.Companion.CompanionHost.NeedsYou(
            () => doctorService.LastFailCount + kernelMemory.NeedsYou().Count + (SeesConciergeActions() ? conciergeApprovals.PendingCount : 0), Companion);
        Window.ExtraAlerts = () =>
        {
            var alerts = new List<(DateTimeOffset At, string Kind, string Title, string? Team)>();
            foreach (var k in kernelMemory.NeedsYou()) alerts.Add((k.At, k.Kind, k.Title, null));
            if (SeesConciergeActions())
                foreach (var e in conciergeApprovals.Pending()) alerts.Add((e.Asked, "action", $"{e.Tool}: {e.Plan.Split('\n', 2)[0].Trim()}", e.Team));
            return alerts;
        };
        // A finished export or import is a notification: its id is the op's, its fingerprint the time it ended.
        Window.ExtraNotices = () => Bus.PackageBellEntries().Select(PackageNotice);
        // A state change or Run anyway: the screens read the overview again.
        kernelMemory.StateChanged += _ => Changes.Overview();
    }

    /// <summary>A finished background export or import as a notification: its id is the op's, its fingerprint the time it ended.</summary>
    internal static Yawble.Core.Ui.Routes.OverviewRoutes.Notice PackageNotice(Yawble.Core.Bus.PackageOpInfo o)
    {
        var at = o.EndedAt ?? o.StartedAt;
        return new(at, Yawble.Core.Ui.Routes.OverviewRoutes.PackageKind, PackageBellTitle(o), o.TeamName,
            o.OpId, at.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture), o.State);
    }

    /// <summary>The bell line of a finished background export or import.</summary>
    internal static string PackageBellTitle(Yawble.Core.Bus.PackageOpInfo o) => (o.Op, o.State) switch
    {
        ("export", "done") => $"Export of {o.TeamName} finished: {o.Path}",
        ("export", _) => $"Export of {o.TeamName} failed: {o.Error}",
        (_, "done") => $"Import of {o.TeamName} finished",
        _ => $"Import of {o.TeamName} failed: {o.Error}",
    };

    /// <summary>Whether the caller sees the Concierge's requests for approval in Needs you: the window and Cloud Link viewers.</summary>
    internal static bool SeesConciergeActions() =>
        Yawble.Core.Provenance.Actor.Current?.Via is Yawble.Core.Provenance.Actor.App or Yawble.Core.Provenance.Actor.Cloud;

    /// <summary>The dispatcher answers with the Cloud Link's own operations; a remote viewer's calls come back through the dispatcher.</summary>
    private void BindDispatcherToLink() => _dispatcherForLink.Bind(Dispatcher);

    /// <summary>The dispatcher answers with the window's operations; a decision option's action goes back through the dispatcher.</summary>
    /// <summary>What a quiet moment asks about: the bus, the Cloud Link's viewers, the Concierge and the scripts' chats.</summary>
    private void BindAutoRestart() =>
        AutoRestart.Sources = Yawble.Core.Updates.BusQuietSources.Make(Bus, () => Link.ViewerCount,
            () => Concierge.AnyTurnGoing, () => Window.Scripts?.Code?.AnyWorking == true);

    private void BindDispatcherToWindow()
    {
        Window.ChangeEvents = true;
        // A decision option's action (Allow localhost) is applied as the setting's own call, audited as that call.
        Window.Dispatch = (method, p, ct) => Dispatcher.DispatchAsAsync(Yawble.Core.Provenance.Actor.Current ?? Yawble.Core.Provenance.Actor.Window, method, p, ct);
    }

    // ---------------------------------------------------------------- a service handed to one that is made before it

    /// <summary>The backup service is made before the database is migrated; it copies the Connections through their service from here on.</summary>
    private void BindConnectionsToBackups() => _host.ConnectionsForBackups.Bind(Connections);

    /// <summary>The Diagnostics log is open before any service: what it writes reaches who tails the logs from here on.</summary>
    private void BindLogTailToDiagnostics() => _host.Diagnostics.Tail = _logTail;

    /// <summary>
    /// The control endpoint of yawble-companion (or its "off" stand-in) is opened by the process after the window's
    /// endpoint: companion.status answers from it from here on. Returns <paramref name="host"/>.
    /// </summary>
    public Yawble.Core.Companion.CompanionHost BindCompanionHost(Yawble.Core.Companion.CompanionHost host)
    {
        _companionHost.Bind(host);
        return host;
    }

    // ---------------------------------------------------------------- what the screens read again on

    /// <summary>
    /// The services made up to the Board say when something a screen shows changed (Ui/ChangeEvents.cs): a saved, removed
    /// or re-marked Connection (no names or values in the event); an ask that came or went; the bus moved; a tool call or
    /// a host task starts or stops waiting for the person's approval; a team's sync note was written or cleared.
    /// </summary>
    private void SubscribeScreenRefreshes()
    {
        Connections.Changed = () => { Events.Publish(Yawble.Core.Connections.ConnectionService.ChangedEvent, null); Changes.Overview(); };
        NetworkAsks.Changed = () => { Events.Publish(Yawble.Core.Integrations.NetworkAskService.ChangedEvent, null); Changes.Overview(); };
        NetworkAsks.Repeated = Changes.Overview; // the same host refused again: the ask's count, a burst of refusals as one event
        ToolAsks.Changed = () => { Events.Publish(Yawble.Core.Integrations.ToolAskService.ChangedEvent, null); Changes.Overview(); };
        ToolAsks.Progress = e => Events.Publish(Yawble.Core.Integrations.ToolAskService.ProgressEvent, e);
        FolderAsks.Changed = () => { Events.Publish(Yawble.Core.Integrations.FolderAskService.ChangedEvent, null); Changes.Overview(); };
        Board.Changed = () => Events.Publish(Yawble.Core.Board.BoardService.ChangedEvent, null); // clear done / restore: open boards refresh
        Bus.KeyClashesChanged += () => Events.Publish(Yawble.Core.Bus.BusEngine.KeyClashesEvent, null); // the clash window refreshes
        Bus.BackgroundOps.Changed += () => { Events.Publish(Yawble.Core.Bus.BusEngine.BackgroundOpsEvent, null); Changes.Overview(); }; // the progress dialog and the bell refresh
        Bus.LeaseChanged = () => Events.Publish(Yawble.Core.Bus.HeavyLease.LeaseChangedEvent, null); // the Monitor's heavy-work line, the member cards
        Bus.ScreensChanged = Bus.Repos is { } movedRepos
            ? () => { Changes.Teams(); movedRepos.NoteBusMoved(); } // a member with a branch conflict may have gone idle
            : Changes.Teams;
        Integrations.AsksChanged = Changes.Overview;
        if (Integrations.HostTasks is { } taskAsks)
        {
            taskAsks.Service.Store.AsksChanged = Changes.Overview;
            taskAsks.Service.Store.RunsChanged = Changes.Overview; // app.overview's host tasks running now
        }
        if (Bus.Repos is { } notedRepos)
        {
            notedRepos.SyncNotesChanged = Changes.Overview;
            // Who is working: a member conflict whose member has no run going or queued and no instruction waiting is the person's.
            var bus = Bus;
            notedRepos.BusyMembers = async (teamId, ct) => Yawble.Core.Teams.TeamRepos.BusyMemberNames(await bus.AgentCardsForScreenAsync(teamId, ct));
        }
        if (Bus.ReleaseChecklist is { } releaseChecklist) releaseChecklist.Changed = Changes.Overview; // Needs you's release setup checklists
        Bus.StallRaised = _ => Changes.Overview(); // a deliverable raised as stalled: Needs you and the OS notification
        Bus.BlockedRaised = _ => Changes.Overview(); // a deliverable blocked on the person: Needs you and the OS notification
        Board.LeftOutChanged = Changes.Overview; // a completed deliverable's card left out of Done raised or settled: Needs you
    }

    /// <summary>
    /// The services made after the Board: the Concierge's requests for approval changed; the Cloud Link's viewers came
    /// or left (the org summary watches for them); a change was made through a call (this window's, another window's, a
    /// cloud viewer's), so every screen reads again; the number of failing health checks changed.
    /// </summary>
    private void SubscribeDispatcherChanges()
    {
        Approvals.Changed = () => { Events.Publish(Yawble.Core.Companion.CompanionService.ChangedEvent, null); Changes.Overview(); };
        Link.ViewersChanged += OrgSummary.ViewersPresent;
        // Team keys and branch parts are reserved with the org over the link; each connect confirms what is unconfirmed.
        var teamKeys = new Yawble.Core.Link.LinkTeamKeyReservations();
        Link.TeamKeys = teamKeys;
        Bus.KeyReservations = teamKeys;
        Link.TeamKeysConnected += async () => await Bus.ConfirmTeamKeysAsync();
        teamKeys.ClashTold += (uid, clash) => _ = Bus.RecordToldKeyClashAsync(uid, clash);
        // Team moves, source side: the cloud's teams.move* messages; the transfer goes over HTTPS with the link's bearer.
        void MoveLog(string line) => _log?.Invoke("team moves: " + line);
        // A site that restarts or is busy is waited for: the one retry rule of the four transfer calls, with its waits in the log.
        var moveCloud = new Yawble.Core.Teams.HttpTeamMoveCloud(new HttpClient(), Link.MoveEndpoint, m => Link.TrySendNow(m),
            new Yawble.Core.Teams.MoveRetry { Log = MoveLog });
        var moveSource = new Yawble.Core.Teams.TeamMoveSource(Bus, moveCloud, Path.Combine(_dataDir, "team-moves"), MoveIdentity);
        var moveCreated = new Yawble.Core.Teams.TeamMoveCreated(_database, Connections, cleanup: Integrations, log: MoveLog);
        var moveTarget = new Yawble.Core.Teams.TeamMoveTarget(Bus, moveCloud, Path.Combine(_dataDir, "team-moves-in"), moveCreated, MoveLog, MoveIdentity);
        Bus.MovedAway = moveSource.MovedAway;
        Bus.MovesOut = moveSource;
        Bus.MovesIn = moveTarget;
        Link.TeamMoves = new Yawble.Core.Link.TeamMoveLink(moveSource, () => Link.AllowsTeamMoves, line => _log?.Invoke("Cloud Link: " + line), moveTarget,
            () => Link.AllowsTeamMovesLinks);
        Link.PersonDetached = MoveIdentity.ForgetAll;
        Dispatcher.Changed = () => { Changes.Teams(); Changes.Overview(); };
        Doctor.FailCountChanged = Changes.Overview;
    }

    // ---------------------------------------------------------------- the check

    /// <summary>
    /// Every member that is set after its service's construction, with whether this start needs it and whether it is set.
    /// <see cref="WiringCheck.Verify"/> on it stops a start that lacks a needed one.
    /// </summary>
    public WiringCheck Wiring()
    {
        var repositories = Bus.Repos is not null;
        var hostTasks = Integrations.HostTasks?.Service;
        var approvals = Approvals;
        return new WiringCheck()
#if YAWBLE_TEST_RUNNERS
            .Required(_busForFakePty)
#endif
            .Required(_scriptRunnerForBus)
            .Required("BusEngine.ScriptMembers", Bus.ScriptMembers, nameof(BindScriptRunnerToBus))
            .Required("ScriptRunner.Decisions", ScriptRunner.Decisions, nameof(MakeScripts))
            .Required("ScriptRunner.Calls", ScriptRunner.Calls, nameof(MakeScripts))
            .RequiredWhen(repositories, "ScriptRunner.Repos", ScriptRunner.Repos, nameof(MakeScripts), NoRepositories)
            .Required("BusEngine.Scripts", Bus.Scripts, nameof(BindScriptToolsToBus))
            .Required("BusEngine.AgentResolver", Bus.AgentResolver, nameof(MakeWindow))
            .Required("UiRpc.Scripts", Window.Scripts, nameof(MakeWindow))
            .Required("BusEngine.ScriptServices", Bus.ScriptServices, nameof(BindScriptServicesToBus))
            .Required("ScriptsRpc.Code", Window.Scripts?.Code, nameof(BindCodeConciergeToScripts))
            .Required("BusEngine.NameGenerator", Bus.NameGenerator, nameof(BindConciergeToBus))
            .Required("BusEngine.ExpiryWarned", Bus.ExpiryWarned, nameof(BindConciergeToBus))
            .Required("BusEngine.DecisionRaised", Bus.DecisionRaised, nameof(BindConciergeToBus))
            .Required(_host.ConnectionsForBackups)
            .Required("BusEngine.Integrations", Bus.Integrations, nameof(BindIntegrationsToBus))
            .Required("ScriptCalls' integrations", _integrationsReady.Task.IsCompleted ? Integrations : null, nameof(BindIntegrationsToScripts))
            .Required("NetworkAskService.Resolve", NetworkAsks.Resolve, nameof(MakeLinkAndIntegrations))
            .Required("BusEngine.NetworkAsks", Bus.NetworkAsks, nameof(BindNetworkAsksToBusAndGateway))
            .RequiredWhen(Launch.Launcher is not null, "LaunchWiring.HostRefusals", Launch.HostRefusals, nameof(BindNetworkAsksToBusAndGateway), NoLauncher)
            .Required("BusEngine.ToolAsks", Bus.ToolAsks, nameof(BindToolAsksToBus))
            .Required("BusEngine.FolderAsks", Bus.FolderAsks, nameof(BindFolderAsksToBus))
            .RequiredWhen(repositories, "IntegrationService.HostTasks", Integrations.HostTasks, nameof(BindHostTasksToIntegrations), NoRepositories)
            .RequiredWhen(repositories, "HostTaskService.ShimDir", hostTasks?.ShimDir, nameof(MakeHostTasks), NoRepositories)
            .RequiredWhen(repositories, "HostTaskService.RepoNamesOf", hostTasks?.RepoNamesOf, nameof(MakeHostTasks), NoRepositories)
            .RequiredWhen(repositories, "HostTaskService.TeamFoldersOf", hostTasks?.TeamFoldersOf, nameof(MakeHostTasks), NoRepositories)
            .Required("ScriptCalls.HostTasks", _scriptHostTasksReady.Task.IsCompleted ? this : null, nameof(BindHostTasksToScripts))
            .Required("BusEngine.Board", Bus.Board, nameof(BindBoardToBus))
            .Required("BusEngine.TranscriptOf", Bus.TranscriptOf, nameof(MakeBoard))
            .Required("ConnectionService.Changed", Connections.Changed, nameof(SubscribeScreenRefreshes))
            .Required("NetworkAskService.Changed", NetworkAsks.Changed, nameof(SubscribeScreenRefreshes))
            .Required("NetworkAskService.Repeated", NetworkAsks.Repeated, nameof(SubscribeScreenRefreshes))
            .Required("ToolAskService.Changed", ToolAsks.Changed, nameof(SubscribeScreenRefreshes))
            .Required("ToolAskService.Progress", ToolAsks.Progress, nameof(SubscribeScreenRefreshes))
            .Required("FolderAskService.Changed", FolderAsks.Changed, nameof(SubscribeScreenRefreshes))
            .Required("BoardService.Changed", Board.Changed, nameof(SubscribeScreenRefreshes))
            .Required("BusEngine.LeaseChanged", Bus.LeaseChanged, nameof(SubscribeScreenRefreshes))
            .Required("BusEngine.ScreensChanged", Bus.ScreensChanged, nameof(SubscribeScreenRefreshes))
            .Required("IntegrationService.AsksChanged", Integrations.AsksChanged, nameof(SubscribeScreenRefreshes))
            .RequiredWhen(repositories, "HostTaskStore.AsksChanged", hostTasks?.Store.AsksChanged, nameof(SubscribeScreenRefreshes), NoRepositories)
            .RequiredWhen(repositories, "HostTaskStore.RunsChanged", hostTasks?.Store.RunsChanged, nameof(SubscribeScreenRefreshes), NoRepositories)
            .RequiredWhen(repositories, "TeamRepos.SyncNotesChanged", Bus.Repos?.SyncNotesChanged, nameof(SubscribeScreenRefreshes), NoRepositories)
            .RequiredWhen(repositories, "TeamRepos.BusyMembers", Bus.Repos?.BusyMembers, nameof(SubscribeScreenRefreshes), NoRepositories)
            .Required(_profilesForChangeLog)
            .Required("BusEngine.AgentChanges", Bus.AgentChanges, nameof(MakeAgentProfiles))
            .Required("BusEngine.Audit", Bus.Audit, nameof(MakeAgentProfiles))
            .Required("UiRpc.Models", Window.Models, nameof(MakeAgentProfiles))
            .Required(_boardForConcierge)
            .RequiredWhen(repositories, "ConciergeService.Actions", Concierge.Actions, nameof(BindActionsToConcierge), NoRepositories)
            .RequiredWhen(repositories, "ConciergeActions.HostTasks", Concierge.Actions?.HostTasks, nameof(BindActionsToConcierge), NoRepositories)
            .Required("DiagnosticLog.Tail", _host.Diagnostics.Tail, nameof(BindLogTailToDiagnostics))
            .Required(_doctorForConcierge)
            .Required(_backupsForConcierge)
            .Required("ConciergeService.Approvals", Concierge.Approvals, nameof(BindApprovalsToConcierge))
            .Required("ConciergeApprovals.Run", approvals.Run, nameof(BindApprovalsToConcierge))
            .Required("ConciergeApprovals.Finished", approvals.Finished, nameof(BindApprovalsToConcierge))
            .RequiredWhen(repositories, "ConciergeActions.Approvals", Concierge.Actions?.Approvals, nameof(BindApprovalsToConcierge), NoRepositories)
            .Required("UiRpc.ExtraNeedsYou", Window.ExtraNeedsYou, nameof(BindNeedsYouToWindow))
            .Required("UiRpc.ExtraAlerts", Window.ExtraAlerts, nameof(BindNeedsYouToWindow))
            .Required("UiRpc.ExtraNotices", Window.ExtraNotices, nameof(BindNeedsYouToWindow))
            .Required(_dispatcherForLink)
            .Required("ConciergeApprovals.Changed", approvals.Changed, nameof(SubscribeDispatcherChanges))
            .Required("RpcDispatcher.Changed", Dispatcher.Changed, nameof(SubscribeDispatcherChanges))
            .Required("CloudLink.PersonDetached", Link.PersonDetached, nameof(SubscribeDispatcherChanges))
            .Required("DoctorService.FailCountChanged", Doctor.FailCountChanged, nameof(SubscribeDispatcherChanges))
            .Required("UiRpc.ChangeEvents", Window.ChangeEvents ? this : null, nameof(BindDispatcherToWindow))
            .Required("UiRpc.Dispatch", Window.Dispatch, nameof(BindDispatcherToWindow))
            .Optional(_companionHost, "until the process has opened the control endpoint: companion.status says it is starting")
            .Optional("BackupService.RestartRequested", _host.Backups.RestartRequested, "Program", "until the process has its stop signal: a restore then asks for no restart");
    }

    // ---------------------------------------------------------------- shared by several services

    private string? TeamDocumentsOf(string team) => Bus.Repos is { } docsOf ? new Yawble.Core.Teams.TeamDocuments(docsOf).Root(team) : null;

    /// <summary>The person's own CLI by the absolute path detection found, never through PATH.</summary>
    private string? HostCliPath(string name) => Yawble.Core.Agents.HostCli.Path(Clis, name);

    /// <summary>One headless run through the launcher (a Concierge turn, a code concierge turn); it fails at once when the launcher is off.</summary>
    private Task<Yawble.Core.Launch.LaunchOutcome> LaunchHeadlessAsync(Yawble.Core.Launch.LaunchRequest request, CancellationToken ct) =>
        Launch.Launcher is { } l
            ? l.RunAsync(request, ct)
            : Task.FromResult(new Yawble.Core.Launch.LaunchOutcome("", Yawble.Core.Launch.RunEnd.StartFailed,
                Launch.Problem ?? "agents cannot run on this computer", null, []));

    // ---------------------------------------------------------------- lifetime

    /// <summary>Registers a service that is disposed when the core's services are (after every one made after it).</summary>
    private T Own<T>(T service) where T : IDisposable
    {
        _owned.Add((service.GetType().Name, () =>
        {
            service.Dispose();
            return ValueTask.CompletedTask;
        }));
        return service;
    }

    private T OwnAsync<T>(T service) where T : IAsyncDisposable
    {
        _owned.Add((service.GetType().Name, service.DisposeAsync));
        return service;
    }

    /// <summary>The services <see cref="DisposeAsync"/> disposes, in the order it disposes them.</summary>
    internal IReadOnlyList<string> DisposalOrder => [.. _owned.Select(o => o.Service).Reverse()];

    /// <summary>
    /// Disposes the owned services, the last made first: the org summary, the code browser, the Concierge's approvals,
    /// the companion service, the integrations, the Cloud Link, the Grok keeper, the bus, the terminal bridge, the
    /// launcher, the change events. One that throws does not keep the others from being disposed; the last exception goes on.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? failed = null;
        for (var i = _owned.Count - 1; i >= 0; i--)
        {
            var dispose = _owned[i].Dispose;
            _owned.RemoveAt(i);
            try { await dispose(); }
            catch (Exception e) { failed = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e); }
        }
        failed?.Throw();
    }
}

/// <summary>Adapts the backup service's list to the doctor's lister seam.</summary>
file sealed class BackupListerAdapter(BackupService s) : Yawble.Core.Ops.IBackupLister
{
    public IReadOnlyList<Yawble.Core.Ops.BackupInfo> List() => s.List().Select(b => new Yawble.Core.Ops.BackupInfo(b.Name, b.Size, b.Reason, b.Time)).ToList();
}
