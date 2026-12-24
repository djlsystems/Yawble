using System.Text.Json.Nodes;
using Yawble.Core.Ipc;
using Yawble.Core.Launch;
using Yawble.Core.Sandboxing;
using Yawble.Core.Policy;
using Yawble.Core.Provenance;

namespace Yawble.Core.Agents;

/// <summary>
/// What the shell calls about agent CLIs, their models and their runs (core side). Every method takes a <c>cli</c> (claude, grok, codex,
/// copilot, yawble-agent) unless noted; nothing returns a secret, and the environment is only ever NAMES. For an agent that does not
/// run (AgentClis.RunRefusal), or a custom agent based on it, commandLine, models, versionStatus, checkForUpdates, install, update and
/// signIn are refused: "not_offered" with its notice.
/// <list type="bullet">
/// <item><c>agents.commandLine</c> {cli, model?} or {team, member} -> {cli, model: {value, source}, headless: {argv[], env[]}, interactive: {argv[], env[]}}.
/// The argv is the launched one with &lt;prompt&gt;, &lt;session id&gt;, &lt;workspace&gt;/.yawble/mcp.json placeholders. Each kind also has
/// launch[] (the executable / launcher tokens) and groups[] ({tokens[], locked, tail, removed, reason}: the built-in arguments,
/// from the same AgentPresets.BuiltIn the launch uses). A draft (an agent being edited) is {cli, model?, argsBefore?, argsAfter?,
/// removedArgs?}: with any of the three lists, the base CLI is described with those changes (validated first: bad_params).
/// signInMode is where the agent's model sign-in is during its runs: "held" (the gateway holds it; the run has a run token or
/// placeholder only) or "copied" (the sign-in itself is inside the run); each kind has its own signInMode too, and the
/// top-level one is "copied" when either kind is.</item>
/// <item><c>agents.models</c> {cli, refresh?} -> {models[], source, items: [{model, from, fromLabel}]}: the union of the CLI's own listing
/// (from "cli", "the CLI"), the person's CLI settings (from "settings", "your Codex settings"), the models this CLI's runs used over the
/// last 90 days (from "runs", "your runs") and the built-in list (from "builtin", "built-in"), in that order, each model once.
/// models[] is the items' models; source is the first item's from. Kept per CLI for a few minutes; refresh: true asks again.
/// No listing prompts, signs in or writes the person's CLI folder (<see cref="ModelCatalog"/>, <see cref="CliModelListing"/>).</item>
/// <item><c>agents.defaultModels</c> -> {claude: "", grok: "gpt-...", ...} ("" = the CLI's default).</item>
/// <item><c>agents.setDefaultModel</c> {cli, model} -> {cli, previous, model}. The person or the Concierge only.</item>
/// <item><c>agents.resolveModel</c> {team, member} or {cli, model?} -> {model, source: member|agent|settings|cli, label}: the member's model,
/// else the agent's default, else the model the person's CLI settings name (label e.g. "Your Codex settings (gpt-6.1-sol)"), else the CLI's
/// own default (label "The CLI's default"); label e.g. "Agent default (opus)".</item>
/// <item><c>agents.versionStatus</c> {cli} -> {cli, detected, lastRun, changed}; for yawble-agent also latest (the version Yawble
/// Cloud's release list offers, null when it cannot be read) and updateAvailable.</item>
/// <item><c>agents.checkForUpdates</c> {cli} -> {opened, command[]}: opens a visible terminal running the CLI's own update command. The person's window only.
/// For yawble-agent no terminal: {opened: false, command: [], latest, updateAvailable} from the release list.</item>
/// <item><c>agents.install</c> {cli}: a visible terminal running the maker's install command, {opened, command[]}; for yawble-agent the
/// core installs it from the release list (<see cref="YawbleAgentInstaller"/>): {installed: true, version, path}.</item>
/// <item><c>agents.signIn</c> {cli: "grok-unified"} -> {opened: true, command}: a terminal window running the installed grok's `login` against the
/// person's own Grok home (it sets <see cref="GrokSignIn.ChooserVariable"/>, though grok 2.0.25 showed its sign-in menu without it). Any other cli: bad_params; not installed or the wrong build, or no terminal: unavailable
/// (the message holds the command to run). The app's window only.</item>
/// <item><c>agents.allowSignInRead</c> {cli: "copilot"} -> {result: allowed|denied|noAnswer|notFound|busy|notNeeded}: macOS asks the person, on
/// this computer's screen, whether Yawble may read Copilot's own sign-in (<see cref="Credentials.ICopilotSignInPermission"/>). Answers within
/// <see cref="AllowSignInReadLimit"/>; a later answer still counts. notNeeded where nothing is ever asked. Any other cli: bad_params. The app's window only.</item>
/// <item><c>agents.update</c> {cli}: yawble-agent only, in the core: {updated, version, path} (updated false: already the newest).</item>
/// <item><c>agents.runRecords</c> {team?, member?, limit?} -> runs, newest first: agent, model, modelSource, cliVersion, argv[], startedAt, endedAt (UTC).</item>
/// </list>
/// </summary>
public sealed class AgentInfoRpc(
    SandboxLauncher launcher,
    AgentDefaultsStore defaults,
    ModelCatalog catalog,
    ICliDetector clis,
    RunRecordStore records,
    IMemberDirectory members,
    IUpdateTerminal terminal,
    Profiles.IAgentResolver? agents = null,
    Profiles.AgentChangeLog? changes = null,
    YawbleAgentInstaller? yawbleAgent = null)
{
    /// <summary>The organization's computer policy (<see cref="Link.PolicyView"/>); null while none is applied.</summary>
    public Func<Link.PolicyView?>? PolicyOf { get; set; }

    private Link.PolicyView? Policy => PolicyOf?.Invoke() is { Managed: true } v ? v : null;

    public static bool Handles(string method) => method is "agents.commandLine" or "agents.models" or "agents.defaultModels"
        or "agents.setDefaultModel" or "agents.resolveModel" or "agents.versionStatus" or "agents.checkForUpdates" or "agents.install"
        or "agents.update" or "agents.runRecords" or "agents.signIn" or "agents.allowSignInRead";

    /// <summary>What a cloud viewer reads for agents.signIn: the terminal opens on the computer itself.</summary>
    public const string SignInWindowOnly = "Signing in opens a terminal on the computer itself: do it in the Yawble window there";

    /// <summary>How long agents.allowSignInRead waits for the person.</summary>
    public static readonly TimeSpan AllowSignInReadLimit = TimeSpan.FromSeconds(120);

    /// <summary>That limit; a test sets a shorter one.</summary>
    internal TimeSpan PermissionLimit { get; set; } = AllowSignInReadLimit;

    /// <summary>The only caller of the read that may ask the person: every other one uses the silent read.</summary>
    private async Task<JsonNode?> AllowSignInReadAsync(JsonObject? p, CancellationToken ct)
    {
        if (Actor.Current is not { Via: Actor.App, ReadOnly: false })
            throw new RpcException("forbidden", Actor.Current is { Via: Actor.Cloud } ? Link.RemoteAccess.AllowSignInReadRefusal
                : "permission to read a sign-in is given by the person, in the app's window on this computer");
        if (p?["cli"] is not JsonValue v || !v.TryGetValue<string>(out var asked) || asked != AgentClis.Copilot)
            throw new RpcException("bad_params", "cli must be \"copilot\": only GitHub Copilot's sign-in needs this permission");
        var result = SignInCatalog.CopilotReader is Credentials.ICopilotSignInPermission permission
            ? await permission.AskAsync(PermissionLimit, ct)
            : Credentials.CopilotPermission.NotNeeded;
        return new JsonObject
        {
            ["result"] = result switch
            {
                Credentials.CopilotPermission.Allowed => "allowed",
                Credentials.CopilotPermission.Denied => "denied",
                Credentials.CopilotPermission.NotFound => "notFound",
                Credentials.CopilotPermission.Busy => "busy",
                Credentials.CopilotPermission.NotNeeded => "notNeeded",
                _ => "noAnswer",
            },
        };
    }

    /// <summary>The OS whose terminal the sign-in, an install or an update opens (this computer's; a test sets another).</summary>
    public TargetOs TerminalOs { get; set; } = TargetOsExtensions.Host;

    /// <summary>Finds a terminal program on the PATH (Linux); a test sets a fake.</summary>
    public Func<string, string?> FindTerminal { get; set; } = Integrations.CliRunner.Find;

    /// <summary>Starts the terminal; a test sets a fake so no real window ever opens.</summary>
    public Action<Integrations.TerminalStart> StartTerminal { get; set; } = Integrations.IntegrationService.LaunchTerminal;

    /// <summary>The person's own home folder and environment (a test sets its own).</summary>
    public string UserHome { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public Func<string, string?> EnvironmentVariable { get; set; } = Environment.GetEnvironmentVariable;

    /// <summary>
    /// agents.signIn {cli: "grok-unified"} -> {opened, command}: the installed grok's own `grok login` with the person's own Grok
    /// home, in a terminal window on this computer. Never the app-private Grok home (the Settings pane's). The command still sets
    /// <see cref="GrokSignIn.ChooserVariable"/>, though grok 2.0.25 showed its sign-in menu without it.
    /// </summary>
    private async Task<JsonNode?> SignInAsync(JsonObject? p, CancellationToken ct)
    {
        // The window only: a terminal opens on this computer's screen, so a cloud viewer is refused at any access.
        if (Actor.Current is not { Via: Actor.App, ReadOnly: false })
            throw new RpcException("forbidden", Actor.Current is { Via: Actor.Cloud } ? SignInWindowOnly : "signing in is started by the person, in the app's window on this computer");
        var asked = p?["cli"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        if (Profiles.AgentResolvers.RunRefusal(agents, asked) is { } doesNotRun) throw new RpcException("not_offered", doesNotRun);
        if (asked != AgentClis.GrokUnified) throw new RpcException("bad_params", "cli must be \"grok-unified\": only Grok (unified) is signed in from here");
        var found = (await clis.DetectAllAsync(ct)).FirstOrDefault(d => d.CliId == AgentClis.GrokUnified);
        RefuseNotOnThisSystem(found);
        if (!GrokSignIn.SignInAvailable) throw new RpcException("unavailable", GrokSignIn.SignInUnavailable);
        if (found is not { Found: true } || (found.LauncherPath ?? found.ExecutablePath) is not { Length: > 0 } path)
            throw new RpcException("unavailable", "Grok (unified) is not installed on this computer; install it first (Agents, Install).");
        if (found.WrongAgent is { } wrong) throw new RpcException("unavailable", wrong);
        var command = found.SignIn?.SignInCommand ?? GrokSignIn.Command(TerminalOs, path);
        var grokHome = EnvironmentVariable("GROK_HOME") is { Length: > 0 } g ? g : null;
        try
        {
            StartTerminal(Integrations.LoginTerminal.GrokSignIn(path, UserHome, grokHome, command, TerminalOs, FindTerminal, Path.GetTempPath()));
        }
        catch (Integrations.NoTerminalException e)
        {
            throw new RpcException("unavailable", e.Message);
        }
        catch (Exception e) when (e is ArgumentException or System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            throw new RpcException("unavailable", $"Could not open a terminal. Open your own terminal and run: {command}");
        }
        return new JsonObject { ["opened"] = true, ["command"] = command };
    }

    /// <summary>An agent that cannot run on this system is not signed in, installed or updated from here: "unavailable", with its reason.</summary>
    private static void RefuseNotOnThisSystem(DetectedCli? found)
    {
        if (found?.NotOnThisSystemReason is { } reason) throw new RpcException("unavailable", reason);
    }

    public async Task<JsonNode?> DispatchAsync(string method, JsonObject? p, CancellationToken ct)
    {
        switch (method)
        {
            case "agents.commandLine":
            {
                AgentCli cli;
                ModelResolution resolved;
                ArgvCustomization? custom;
                string agent;
                if (Draft(p) is { } draft)
                {
                    // An agent being edited: its base CLI with the draft's changes (validated first) and the draft's model.
                    cli = Cli(p);
                    var problems = AgentPresets.ValidateCustomization(cli, draft);
                    if (problems.Count > 0) throw new RpcException("bad_params", string.Join("; ", problems));
                    resolved = AgentModels.Resolve(null, OptModel(p), cli, catalog.Settings);
                    custom = draft;
                    agent = cli.Id();
                }
                else
                {
                    var (c, member, memberModel) = Subject(p);
                    cli = Runs(c);
                    resolved = Resolve(cli, member, memberModel);
                    custom = member?.Custom;
                    agent = member?.Agent ?? cli.Id();
                }
                var lines = await launcher.DescribeAsync(cli, resolved.Model, custom, ct);
                return new JsonObject
                {
                    ["cli"] = cli.Id(),
                    ["agent"] = agent,
                    ["model"] = Model(resolved, cli),
                    ["signInMode"] = lines.SignInMode,
                    ["headless"] = Lines(lines.Headless, lines.HeadlessGroups, lines.HeadlessMode),
                    ["interactive"] = Lines(lines.Interactive, lines.InteractiveGroups, lines.InteractiveMode),
                };
            }
            case "agents.models":
            {
                var asked = Cli(p);
                var listing = await catalog.ListAsync(asked, p?["refresh"] is JsonValue r && r.TryGetValue<bool>(out var refresh) && refresh, ct);
                var policy = Policy;
                return new JsonObject
                {
                    // "Not allowed by <Org>" while the computer policy leaves the agent or a model out; null when allowed or unmanaged.
                    ["notAllowed"] = policy?.DisallowedReason(asked.Id(), null),
                    ["models"] = new JsonArray(listing.Models.Select(m => (JsonNode?)m).ToArray()),
                    ["source"] = listing.Source,
                    // The CLI gave its own listing: a stored name not in "models" is one it no longer offers.
                    ["listed"] = listing.Listed,
                    ["retired"] = new JsonArray(ModelCatalog.Retired(Cli(p)).Select(m => (JsonNode?)m).ToArray()),
                    ["items"] = new JsonArray(listing.Items.Select(i => (JsonNode?)new JsonObject
                    {
                        ["model"] = i.Model, ["from"] = i.From, ["fromLabel"] = i.FromLabel,
                        ["notAllowed"] = policy?.DisallowedReason(asked.Id(), i.Model),
                    }).ToArray()),
                };
            }
            case "agents.defaultModels":
            {
                var o = new JsonObject();
                foreach (var (cli, model) in defaults.All()) o[cli.Id()] = model;
                // The policy's default model stands in for an agent with none saved: it is shown, never stored, so a saved choice stays.
                if (Policy?.Default() is { } d && o[d.Agent] is JsonValue shown && shown.TryGetValue<string>(out var saved)
                    && string.IsNullOrEmpty(saved) && Policy.IsModelAllowed(d.Agent, d.Model))
                    o[d.Agent] = d.Model;
                return o;
            }
            case "agents.setDefaultModel":
            {
                if (Actor.Current is not { Via: Actor.Concierge } && !Link.RemoteAccess.Permits(Actor.Current))
                    throw new RpcException("forbidden", Actor.Current is { Via: Actor.Cloud } ? Link.RemoteAccess.ReadOnlyRefusal
                        : "an agent's default model is changed by the person (the app's window) or the Concierge");
                var cli = BuiltInCli(p);
                var model = OptModel(p) ?? "";
                try
                {
                    var previous = defaults.Set(cli, model);
                    // The change log: the same row agentProfiles.setDefaultModel writes (one per real change).
                    changes?.RecordDefaultModelChange(Profiles.AgentProfileStore.BuiltInName(cli), previous, model.Trim(),
                        Actor.Current?.Via == Actor.Concierge ? Profiles.AgentChangeLog.HowConciergeTool : Profiles.AgentChangeLog.HowSettings);
                    return new JsonObject { ["cli"] = cli.Id(), ["previous"] = previous, ["model"] = model.Trim() };
                }
                catch (ArgumentException e) { throw new RpcException("bad_params", e.Message); }
            }
            case "agents.resolveModel":
            {
                var (cli, member, memberModel) = Subject(p);
                return Model(Resolve(cli, member, memberModel), cli);
            }
            case "agents.versionStatus":
            {
                var cli = Cli(p);
                var detected = (await clis.DetectAllAsync(ct)).FirstOrDefault(d => d.CliId == cli.Id())?.Version;
                var last = records.LastVersion(cli.Id());
                var status = new JsonObject
                {
                    ["cli"] = cli.Id(), ["detected"] = detected, ["lastRun"] = last,
                    ["changed"] = detected is not null && last is not null && !string.Equals(detected, last, StringComparison.Ordinal),
                };
                if (cli == AgentCli.YawbleAgent)
                {
                    // The newest version Yawble Cloud offers (reused for a few minutes); null when its release list cannot be read.
                    var latest = yawbleAgent is null ? null : await yawbleAgent.LatestVersionAsync(ct);
                    status["latest"] = latest;
                    status["updateAvailable"] = detected is not null && latest is not null && YawbleAgentInstaller.IsNewer(latest, detected);
                }
                return status;
            }
            case "agents.checkForUpdates":
            {
                if (!Link.RemoteAccess.Permits(Actor.Current))
                    throw new RpcException("forbidden", Actor.Current is { Via: Actor.Cloud } ? Link.RemoteAccess.ReadOnlyRefusal
                        : "an update is started by the person, in the app's window on this computer");
                var cli = Cli(p);
                var found = (await clis.DetectAllAsync(ct)).FirstOrDefault(d => d.CliId == cli.Id());
                RefuseNotOnThisSystem(found); // the grok it would update is the other agent's
                if (found is not { Found: true, ExecutablePath: { } exe })
                    throw new RpcException("unavailable", $"{cli.Id()} is not installed on this computer");
                if (cli == AgentCli.YawbleAgent)
                {
                    // No terminal: the newest version is read from Yawble Cloud's release list; agents.update installs it.
                    var installer = YawbleAgentOrRefuse();
                    try
                    {
                        var latest = (await installer.ReadManifestAsync("nothing was checked", ct)).Version;
                        return new JsonObject
                        {
                            ["opened"] = false, ["command"] = new JsonArray(), ["latest"] = latest,
                            ["updateAvailable"] = YawbleAgentInstaller.IsNewer(latest, found.Version),
                        };
                    }
                    catch (YawbleAgentInstallException e) { throw new RpcException("unavailable", e.Message); }
                }
                if (cli == AgentCli.Copilot && TerminalOs != TargetOs.Windows)
                    throw new RpcException("unavailable", CopilotDetector.PosixUpdateRefusal(exe, found.InstallKind));
                var command = UpdateCommands.For(cli, exe) ?? throw new RpcException("unavailable", $"the app does not know an update command for {cli.Id()}");
                try { terminal.Open($"Update {cli.Id()}", command); }
                catch (Exception e) when (e is PlatformNotSupportedException or System.ComponentModel.Win32Exception)
                {
                    throw new RpcException("unavailable", e.Message);
                }
                return new JsonObject { ["opened"] = true, ["command"] = new JsonArray(command.Select(c => (JsonNode?)c).ToArray()) };
            }
            case "agents.install":
            {
                if (!Link.RemoteAccess.Permits(Actor.Current))
                    throw new RpcException("forbidden", Actor.Current is { Via: Actor.Cloud } ? Link.RemoteAccess.ReadOnlyRefusal
                        : "an agent CLI is installed by the person, in the app's window on this computer");
                var cli = Cli(p);
                var found = (await clis.DetectAllAsync(ct)).FirstOrDefault(d => d.CliId == cli.Id());
                RefuseNotOnThisSystem(found);
                if (found is { Found: true })
                    throw new RpcException("unavailable", $"{cli.Id()} is already installed ({found.ExecutablePath}); use Update");
                if (cli == AgentCli.YawbleAgent)
                {
                    // In the core, from Yawble Cloud's release list, checked against its SHA-256: no terminal.
                    var installer = YawbleAgentOrRefuse();
                    try
                    {
                        var done = await installer.InstallAsync(ct);
                        return new JsonObject { ["installed"] = true, ["version"] = done.Version, ["path"] = done.Path };
                    }
                    catch (YawbleAgentInstallException e) { throw new RpcException("unavailable", e.Message); }
                }
                if (cli == AgentCli.Copilot && TerminalOs != TargetOs.Windows)
                    throw new RpcException("unavailable", CopilotDetector.PosixInstallRefusal);
                var command = InstallCommands.For(cli)
                    ?? throw new RpcException("unavailable", $"{cli.Id()} has no install command; install it from its maker's site");
                try { terminal.Open($"Install {cli.Id()}", command); }
                catch (Exception e) when (e is PlatformNotSupportedException or System.ComponentModel.Win32Exception)
                {
                    throw new RpcException("unavailable", e.Message);
                }
                return new JsonObject { ["opened"] = true, ["command"] = new JsonArray(command.Select(c => (JsonNode?)c).ToArray()) };
            }
            case "agents.signIn":
                return await SignInAsync(p, ct);
            case "agents.allowSignInRead":
                return await AllowSignInReadAsync(p, ct);
            case "agents.update":
            {
                if (!Link.RemoteAccess.Permits(Actor.Current))
                    throw new RpcException("forbidden", Actor.Current is { Via: Actor.Cloud } ? Link.RemoteAccess.ReadOnlyRefusal
                        : "an update is started by the person, in the app's window on this computer");
                var cli = Cli(p);
                if (cli != AgentCli.YawbleAgent)
                    throw new RpcException("unavailable", $"The app updates only Yawble Agent itself; use Check for updates for {cli.Id()}.");
                var installer = YawbleAgentOrRefuse();
                var found = (await clis.DetectAllAsync(ct)).FirstOrDefault(d => d.CliId == cli.Id());
                if (found is not { Found: true, ExecutablePath: { } exe })
                    throw new RpcException("unavailable", "Yawble Agent is not installed on this computer; use Install.");
                // Only the copy the app installs (where the detector looks first) is replaced: one elsewhere is the person's own.
                if (!SamePath(exe, installer.TargetPath) && !SamePath(found.LauncherPath, installer.TargetPath))
                    throw new RpcException("unavailable", $"Yawble Agent at {exe} was not installed by the app; update it where you installed it.");
                try
                {
                    var done = await installer.UpdateAsync(found.Version, ct);
                    return new JsonObject { ["updated"] = done.Changed, ["version"] = done.Version, ["path"] = done.Path };
                }
                catch (YawbleAgentInstallException e) { throw new RpcException("unavailable", e.Message); }
            }
            case "agents.runRecords":
            {
                // A cloud viewer is not shown the window's own agent Terminal / Test sessions (team _agent-test), asked for or not.
                var hideAgentTests = Actor.Current?.Via == Actor.Cloud;
                var rows = records.Recent(p?["team"]?.GetValue<string>(), p?["member"]?.GetValue<string>(), p?["limit"]?.GetValue<int>() ?? 100,
                    hideAgentTests ? AgentTestSessions.Team : null);
                return new JsonArray(rows.Select(r => (JsonNode?)new JsonObject
                {
                    ["runKey"] = r.RunKey, ["team"] = r.Team, ["member"] = r.Member, ["cli"] = r.Cli, ["kind"] = r.Kind,
                    ["agent"] = r.Agent, ["model"] = r.Model, ["modelSource"] = r.ModelSource, ["cliVersion"] = r.CliVersion,
                    ["argv"] = r.Argv is null ? null : JsonNode.Parse(r.Argv),
                    ["startedAt"] = r.StartedAt, ["endedAt"] = r.EndedAt, ["endClass"] = r.EndClass,
                }).ToArray());
            }
            default:
                throw new RpcException("unknown_method", $"no method named '{method}'");
        }
    }

    private YawbleAgentInstaller YawbleAgentOrRefuse() =>
        yawbleAgent ?? throw new RpcException("unavailable", "The app cannot install Yawble Agent on this computer; install it from https://cloud.yawble.ai/agent.");

    private static bool SamePath(string? a, string b) =>
        a is not null && string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>The CLI asked about: a built-in's id, or a custom agent's name (its base CLI).</summary>
    private AgentCli Cli(JsonObject? p)
    {
        try { return Runs(Profiles.AgentResolvers.Resolve(agents, p?["cli"]?.GetValue<string>() ?? "").Cli); }
        catch (ArgumentException e) { throw new RpcException("bad_params", e.Message); }
    }

    /// <summary>The CLI, unless nothing runs on it: then "not_offered" with its notice, before anything is looked for on this computer.</summary>
    private static AgentCli Runs(AgentCli cli) => cli.RunRefusal() is { } notice ? throw new RpcException("not_offered", notice) : cli;

    /// <summary>A built-in's id only: an agent's default model is set per built-in (a custom agent's is saved with the agent).</summary>
    private static AgentCli BuiltInCli(JsonObject? p)
    {
        try { return AgentClis.Parse(p?["cli"]?.GetValue<string>() ?? ""); }
        catch (ArgumentException e) { throw new RpcException("bad_params", e.Message); }
    }

    /// <summary>The agent asked about: a member's (team + member) or a bare CLI with an optional model.</summary>
    private (AgentCli Cli, LaunchMember? Member, string? Model) Subject(JsonObject? p)
    {
        var team = p?["team"]?.GetValue<string>();
        var name = p?["member"]?.GetValue<string>();
        if (team is not null && name is not null)
        {
            var m = members.Find(team, name) ?? throw new RpcException("not_found", $"no member {team}/{name}");
            return (m.Cli, m, m.Model);
        }
        // A bare cli may be a custom agent's name: it brings its argv changes and default model like a member of it.
        var asked = p?["cli"]?.GetValue<string>() ?? "";
        try
        {
            var agent = Profiles.AgentResolvers.Resolve(agents, asked);
            var model = OptModel(p);
            return (agent.Cli, agent.Custom ? new LaunchMember(0, "", "", agent.Cli, Model: model, Agent: agent.Name, Custom: agent.Argv, AgentModel: agent.DefaultModel) : null, model);
        }
        catch (ArgumentException e) { throw new RpcException("bad_params", e.Message); }
    }

    private ModelResolution Resolve(AgentCli cli, LaunchMember? member, string? memberModel) =>
        AgentModels.Resolve(memberModel, member?.Agent is not null ? member.AgentModel : defaults.Get(cli), cli, catalog.Settings);

    private static JsonObject Model(ModelResolution r, AgentCli cli) => new()
    {
        ["model"] = r.Model, ["source"] = r.Source, ["label"] = AgentModels.Label(r, cli),
    };

    /// <summary>The optional "model" parameter: a string or absent; anything else is bad_params.</summary>
    private static string? OptModel(JsonObject? p) => p?["model"] switch
    {
        null => null,
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        _ => throw new RpcException("bad_params", "'model' is a string"),
    };

    /// <summary>
    /// A draft's argv changes (argsBefore / argsAfter / removedArgs), or null when none of the three lists is given.
    /// </summary>
    private static ArgvCustomization? Draft(JsonObject? p)
    {
        if (p is null || !(p.ContainsKey("argsBefore") || p.ContainsKey("argsAfter") || p.ContainsKey("removedArgs"))) return null;
        return new ArgvCustomization(Strings(p, "argsBefore"), Strings(p, "argsAfter"), Strings(p, "removedArgs"));
    }

    private static List<string> Strings(JsonObject p, string key) => p[key] switch
    {
        null => [],
        JsonArray a => [.. a.Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s : throw new RpcException("bad_params", $"'{key}' is a list of strings"))],
        _ => throw new RpcException("bad_params", $"'{key}' is a list of strings"),
    };

    private static JsonObject Lines(CommandLineDescription d, CommandLineGroups g, CredentialMode mode) => new()
    {
        ["signInMode"] = AgentPresets.SignInMode(mode),
        ["argv"] = new JsonArray(d.Argv.Select(a => (JsonNode?)a).ToArray()),
        ["env"] = new JsonArray(d.EnvNames.Select(a => (JsonNode?)a).ToArray()),
        ["launch"] = new JsonArray(g.Launch.Select(a => (JsonNode?)a).ToArray()),
        ["groups"] = new JsonArray(g.Groups.Select(x => (JsonNode?)new JsonObject
        {
            ["tokens"] = new JsonArray(x.Tokens.Select(t => (JsonNode?)t).ToArray()),
            ["locked"] = x.Locked, ["tail"] = x.Tail, ["removed"] = x.Removed, ["reason"] = x.Reason,
        }).ToArray()),
    };
}
