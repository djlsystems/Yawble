using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Teams;

namespace Yawble.Core.Scripts;

/// <summary>What the Concierge's and a paired program's script tools work on: the scripts' rows, folders and runner.</summary>
/// <param name="TeamHasIntegration">Whether a team (by name) has an integration of a name: a check names one it lacks.</param>
public sealed record ScriptServices(ScriptStore Store, ScriptFolders Folders, ScriptRunner Runner, Func<string, string, bool> TeamHasIntegration)
{
    /// <summary>How long script_test_run and script_run wait for the run they started before they answer "still going".</summary>
    public TimeSpan RunWait { get; init; } = TimeSpan.FromMinutes(3);

    /// <summary>
    /// Whether a turn of a script's code concierge runs now (by the script's id). While it does, the working files are
    /// that turn's: script_write is refused, as the window's own file changes are.
    /// </summary>
    public Func<long, bool> CodeConciergeWorking { get; init; } = _ => false;
}

/// <summary>What a script tool does, and so what it needs from the person.</summary>
public enum ScriptToolClass
{
    /// <summary>Reads only: allowed in every turn.</summary>
    Read,

    /// <summary>Changes a script's working files or test-runs them: needs the person's own message at this computer, and no yes.</summary>
    Change,

    /// <summary>Makes a script, makes working files live, enables or disables a script on a team, runs live or changes what runs unattended: needs the person's yes to the exact plan.</summary>
    NeedsYes,
}

/// <summary>One script tool: its name and its class.</summary>
public sealed record ScriptChatToolInfo(string Name, ScriptToolClass Class);

/// <summary>A call that waits for the person's yes: the exact text to show them, and the key the yes is bound to (the same
/// arguments on the same files give the same key; a change in what would be done gives another).</summary>
public sealed record ScriptToolYes(string Plan, string Key);

/// <summary>
/// The script tools for a chat that builds scripts for the person: the Concierge, and a paired program through the companion,
/// with the tool that allows one API action a script's call needs.
/// A script stands alone and teams enable it: a tool takes the script (its name or key) and, where a team's use of it
/// is meant (a run, a Test run, the runs, the settings, a trigger), the team, which may be left out when exactly one
/// team uses the script. Reads, working-file changes and Test runs work on <see cref="ScriptServices"/>
/// directly. Creating a script, saving one, enabling or disabling one on a team and changing its settings go through the scripts.* calls of the window
/// (<paramref name="ui"/>), which let them pass only under an actor that carries the person's yes; a trigger is saved with
/// triggers.save. The yes itself is the caller's flow: ask <see cref="YesNeededAsync"/> first, then <see cref="CallAsync"/>
/// once the person said yes, acting as an actor with ApprovedBy set.
/// </summary>
public sealed class ScriptChatTools(BusEngine bus, Func<string, JsonObject?, CancellationToken, Task<JsonNode?>> ui)
{
    public const string ScriptsList = "scripts_list", ScriptGet = "script_get", ScriptRuns = "script_runs", ScriptRunGet = "script_run_get",
        ScriptCheck = "script_check", ScriptPaused = "script_paused", ScriptWrite = "script_write", ScriptTestRun = "script_test_run", ScriptCreate = "script_create",
        ScriptSave = "script_save", ScriptRun = "script_run", ScriptTriggerSet = "script_trigger_set", ScriptSettingsSet = "script_settings_set",
        ScriptEnable = "script_enable", ScriptDisable = "script_disable", IntegrationActionAllow = "integration_action_allow";

    /// <summary>The most text script_get returns for the files asked for, all together.</summary>
    public const int MaxFileChars = 60_000;

    /// <summary>The most files one script_create or script_write call takes.</summary>
    public const int MaxFilesPerCall = 50;

    /// <summary>Every script tool with its class.</summary>
    public static readonly IReadOnlyList<ScriptChatToolInfo> All =
    [
        new(ScriptsList, ScriptToolClass.Read),
        new(ScriptGet, ScriptToolClass.Read),
        new(ScriptRuns, ScriptToolClass.Read),
        new(ScriptRunGet, ScriptToolClass.Read),
        new(ScriptCheck, ScriptToolClass.Read),
        new(ScriptPaused, ScriptToolClass.Read),
        new(ScriptWrite, ScriptToolClass.Change),
        new(ScriptTestRun, ScriptToolClass.Change),
        new(ScriptCreate, ScriptToolClass.NeedsYes),
        new(ScriptSave, ScriptToolClass.NeedsYes),
        new(ScriptRun, ScriptToolClass.NeedsYes),
        new(ScriptTriggerSet, ScriptToolClass.NeedsYes),
        new(ScriptSettingsSet, ScriptToolClass.NeedsYes),
        new(ScriptEnable, ScriptToolClass.NeedsYes),
        new(ScriptDisable, ScriptToolClass.NeedsYes),
        new(IntegrationActionAllow, ScriptToolClass.NeedsYes),
    ];

    /// <summary>The tools' names.</summary>
    public static readonly IReadOnlyList<string> Names = [.. All.Select(t => t.Name)];

    /// <summary>The tools that only read.</summary>
    public static readonly IReadOnlyList<string> Reads = [.. All.Where(t => t.Class == ScriptToolClass.Read).Select(t => t.Name)];

    /// <summary>The tools that change something: only for a turn the person started at this computer.</summary>
    public static readonly IReadOnlyList<string> Acting = [.. All.Where(t => t.Class != ScriptToolClass.Read).Select(t => t.Name)];

    /// <summary>The tools that change working files or test-run them, with no yes.</summary>
    public static readonly IReadOnlyList<string> Changes = [.. All.Where(t => t.Class == ScriptToolClass.Change).Select(t => t.Name)];

    /// <summary>The tools that need the person's yes.</summary>
    public static readonly IReadOnlyList<string> NeedYes = [.. All.Where(t => t.Class == ScriptToolClass.NeedsYes).Select(t => t.Name)];

    /// <summary>Whether <paramref name="name"/> is one of these tools.</summary>
    public static bool Handles(string name) => Names.Contains(name);

    /// <summary>The class of a tool (<see cref="ScriptToolClass.Read"/> for a name that is not one).</summary>
    public static ScriptToolClass ClassOf(string name) => All.FirstOrDefault(t => t.Name == name)?.Class ?? ScriptToolClass.Read;

    private const string YesNote = "Needs the person's yes: the first call shows exactly what it does and returns a token.";

    /// <summary>The tools' MCP definitions (tools/list entries), a fresh copy each call.</summary>
    public static JsonArray Definitions() =>
    [
        Tool(ScriptsList, "Every script, or the scripts enabled on one team: name, the teams that use it (none: it is not enabled anywhere), what it does, " +
                          "whether it is saved, whether it runs now, and its last run with its outcome.",
            P("team", "string", "Only the scripts enabled on this team (its name).", false)),
        Tool(ScriptGet, "One script: the teams that use it, its script.json as the app reads it, its file list, and the text of the files asked for " +
                        "(at most 60000 characters in all). It reads the working files, which differ from the saved version until they are saved. " +
                        "With a team (or when one team uses it): that team's setting values and limits.",
            Script(), Team(),
            new Param("files", new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Paths of the files whose text is wanted (from the file list)." }, false)),
        Tool(ScriptRuns, "A script's last runs, newest first: the team it ran as, status, what started it, whether it was a Test run, when, and the reason of a failed one. " +
                         "With a team: only that team's runs.",
            Script(), Team(),
            P("limit", "integer", "How many (default 10, at most 50).", false)),
        Tool(ScriptRunGet, "One script run: its status, reason, result and the last lines of its output.",
            P("id", "integer", "The run's id (script_runs, script_test_run or script_run).", true)),
        Tool(ScriptCheck, "Check a script's working files as a save does, without saving: a script.json that does not read, a main file that is not there, " +
                          "a JavaScript file that does not parse, each with its file and line, and for every team that uses the script an integration that team does not have.",
            Script(), Team()),
        Tool(ScriptPaused, "A script's breakpoints, and its Debug run when it is paused: where and why (a breakpoint, a step, an uncaught error at the throw), " +
                           "what the run holds meanwhile, the call stack, and the variables of one frame, one level deep. It only reads: the person " +
                           "starts a Debug run and continues, steps and stops it on the Scripts page.",
            Script(), Team(),
            P("frame", "integer", "The frame whose variables are wanted, by its number in the call stack (default: the script's own innermost frame).", false),
            P("open", "string", "An object to open one level instead: the text script_paused gave beside it.", false)),
        Tool(ScriptWrite, "Write or delete working files of a script. Nothing runs working files except a Test run or the person's own Run; triggers, tells " +
                          "and agents run the saved version, which this does not change. The files are the script's: every team that uses it gets them at the next save. " +
                          "Paths are inside the script (lib/x.js).",
            Script(), Team(),
            new Param("files", new JsonObject { ["type"] = "object", ["additionalProperties"] = new JsonObject { ["type"] = "string" }, ["description"] = "Files to write: each path with its whole new text." }, false),
            new Param("delete", new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Paths of files or folders to delete." }, false)),
        Tool(ScriptTestRun, "Test-run a script's working files as one team and get the outcome, result and last output lines. Tells, host tasks and changing integration " +
                            "calls are simulated; what the script itself writes to files is written for real. It runs in that team's sandbox with that team's setting " +
                            "values, so the script must be enabled on a team (script_enable). It waits a few minutes for the run to end; " +
                            "a run still going then is read with script_run_get.",
            Script(), UseTeam(),
            PAny("input", "A sample of what starts the run, as the script's trigger: an object with kind (folder, event, tell, agent, every, cron, once or person) and that kind's fields. Default { kind: person }."),
            P("settings", "object", "Setting values for this run only, by name.", false),
            P("tell_replies", "object", "Made-up replies for the tells the script sends, by member name.", false)),
        Tool(ScriptCreate, "Create a script with unsaved working files (a starter main.js and script.json, or the files given). With a team it is enabled on " +
                           "that team in the same step (a new script member of that team); without one no team uses it yet and it only waits to be written, " +
                           "checked, saved and enabled. Nothing runs it until it is saved. " + YesNote,
            P("name", "string", "The script's name (at most 80 characters; no other script has it).", true),
            P("team", "string", "The team to enable it on (its name). Leave out for a script no team uses yet.", false),
            P("description", "string", "What it does, in a sentence.", false),
            new Param("files", new JsonObject { ["type"] = "object", ["additionalProperties"] = new JsonObject { ["type"] = "string" }, ["description"] = "Its files: each path with its text (main.js, script.json, lib/x.js)." }, false),
            Confirm()),
        Tool(ScriptSave, "Check a script's working files and save them as its saved version: from then on, on every team that uses it, its triggers, tells to it " +
                         "and the team's agents run these files. Files that fail the check are not saved, and the problems are returned. A save that would leave a " +
                         "team without an integration the script names is not made: the teams are returned instead. " + YesNote,
            Script(), Team(), Confirm()),
        Tool(ScriptRun, "Run a script's saved version live as one team: it really tells agents and calls that team's integrations. It waits a few minutes for the " +
                        "run to end; a run still going then is read with script_run_get. Test-run first. " + YesNote,
            Script(), UseTeam(),
            PAny("input", "What the run is given (the script reads it as trigger.input), optional."), Confirm()),
        Tool(ScriptTriggerSet, "Give a team's use of a script a trigger, or change one of its triggers (with id): each fire runs the script's saved version as that team with the fire's " +
                               "details as its trigger. Turning a trigger on (a new enabled trigger, an off one turned on, or an enabled one whose schedule " +
                               "changes) needs the person's yes (the first call shows when it fires and what runs, and returns a token). Turning one off, " +
                               "or saving it with enabled false, needs none.",
            Script(), UseTeam(),
            P("name", "string", "The trigger's name.", true), new Param("schedule", ScriptTriggerSchedules.Schema(), true),
            P("enabled", "boolean", "Default true: the trigger fires. false saves it off.", false),
            P("id", "integer", "Change this trigger (one of this script's on that team); without it a new trigger is made.", false), Confirm()),
        Tool(ScriptSettingsSet, "Set one team's setting values for a script (the settings its script.json declares), its timeout and the most tells one run may send. " +
                                "Each team that uses the script has its own. Only what is given changes. " + YesNote,
            Script(), UseTeam(),
            P("values", "object", "The setting values, by name (they replace the stored values).", false),
            P("timeout_min", "integer", "The longest a run may take, in minutes (1 to 43200); 0 for no timeout.", false),
            P("max_tells", "integer", "The most tells one run may send (0 to 1000).", false), Confirm()),
        Tool(ScriptEnable, "Enable a script on a team: the team gets a script member for it, with its own setting values, triggers, saved values and runs, and its " +
                           "agents may run it. Refused when the script names an integration the team does not have. " + YesNote,
            P("team", "string", "The team's name.", true), Script(), Confirm()),
        Tool(ScriptDisable, "Disable a script on a team: the team's script member for it is removed with its triggers, setting values, saved values and run history. " +
                            "The script itself, its files and its other teams stay. " + YesNote,
            P("team", "string", "The team's name.", true), Script(), Confirm()),
        Tool(IntegrationActionAllow, "Allow one action of an API integration for a team: one team rule for exactly that operation id, as the person's rule " +
                                     "editor writes it. A script's call of it then no longer waits for the person's approval each time (the team's agents may call it " +
                                     "without asking too). An action that is allowed already is answered at once. Not for a mailbox (its operations are not gated by rules). " + YesNote,
            P("team", "string", "The team's name.", true), P("integration", "string", "The API integration's name (\"name\" or \"api:name\").", true),
            P("action", "string", "The action's operation id, as the script's call names it.", true), Confirm()),
    ];

    private ScriptServices Services => bus.ScriptServices ?? throw new ArgumentException("refused: scripts are not available here. Nothing was changed.");

    // ------------------------------------------------------------------ the person's yes

    /// <summary>
    /// What the person must say yes to before this call runs, or null when it runs without: every read, a working-file
    /// change, a Test run, a save that has nothing to save or fails its check (answered with the problems), a trigger
    /// saved off, and an API action that is allowed already. Reads only; a call that would be refused throws its refusal here, before any yes is asked.
    /// </summary>
    public async Task<ScriptToolYes?> YesNeededAsync(string name, JsonObject args, CancellationToken ct)
    {
        if (ClassOf(name) != ScriptToolClass.NeedsYes) return null;
        try
        {
            switch (name)
            {
                case ScriptCreate:
                {
                    var c = await CreatePlanAsync(args, ct);
                    var files = c.Files.Count == 0 ? "a starter main.js and script.json" : string.Join(", ", c.Files.Select(f => $"{f.Path} ({f.Text.Length} characters)"));
                    var plan = (c.Team is { } on
                                   ? $"Create the script \"{c.Name}\" and enable it on team {on.Name}: a new script member of that team, with unsaved working files ({files}).\n"
                                   : $"Create the script \"{c.Name}\", used by no team yet, with unsaved working files ({files}).\n") +
                               (c.Description.Length > 0 ? $"What it does: {c.Description}\n" : "") +
                               "Nothing runs it until it is saved; it is on the Scripts page to read and change.";
                    return new ScriptToolYes(plan, string.Join('\n', name, c.Team?.Id, c.Name.ToLowerInvariant(), c.Description, Fingerprint(c.Files.Select(f => (f.Path, f.Text)))));
                }
                case ScriptSave:
                {
                    var t = await TargetAsync(args, ct);
                    var script = t.Script;
                    // Nothing to say yes to when the save would be refused: the answer is the problems, or the teams it would break.
                    if (Problems(t with { Named = null }).Count > 0 || !await Services.Folders.HasUnsavedAsync(script.Key, ct)) return null;
                    var files = Services.Folders.Files(script.Key).Where(f => !f.Folder).ToList();
                    var manifest = ManifestOf(script);
                    var teams = t.Uses.Count == 0 ? "No team uses it yet, so nothing runs it until it is enabled on one."
                        : $"From then on, on {TeamsText(t.Uses)}, its triggers, tells to it and the team's agents run exactly these files, unattended.";
                    var plan = $"Save the working files of the script \"{script.Name}\" as its saved version. {teams}\n" +
                               $"Files: {string.Join(", ", files.Take(40).Select(f => $"{f.Path} ({f.Size} bytes)"))}{(files.Count > 40 ? $" and {files.Count - 40} more" : "")}\n" +
                               $"Integrations it calls: {(manifest is { Integrations.Count: > 0 } ? string.Join(", ", manifest.Integrations) : "none")}\n" +
                               (script.SavedCommit is null ? "It has no saved version yet: this is its first." : $"It replaces the saved version {Short(script.SavedCommit)}.") +
                               " The files are on the Scripts page to read first.";
                    return new ScriptToolYes(plan, string.Join('\n', name, script.Id, script.SavedCommit, WorkingFingerprint(script), string.Join(',', t.Uses.Select(u => u.TeamId))));
                }
                case ScriptRun:
                {
                    var use = await UseAsync(args, ct);
                    if (use.SavedCommit is null)
                        throw new ArgumentException($"refused: {use.Name} has no saved version yet, so there is nothing to run live. Test-run it with script_test_run, then save it with script_save. Nothing was run.");
                    if (Services.Runner.IsRunning(use.Id))
                        throw new ArgumentException($"refused: {use.Name} is running on {use.Team} now; one run of a script goes at a time on a team. Read it with script_runs. Nothing was started.");
                    var input = args["input"]?.ToJsonString(Plain) ?? "none";
                    var plan = $"Run the script \"{use.Name}\" as team {use.Team} now, LIVE: its saved version {Short(use.SavedCommit)} really tells agents and " +
                               $"calls {use.Team}'s integrations (not a Test run).\nInput: {input}";
                    return new ScriptToolYes(plan, string.Join('\n', name, use.Id, use.SavedCommit, input));
                }
                case ScriptEnable:
                {
                    var (team, script) = await EnablePlanAsync(args, ct);
                    var plan = $"Enable the script \"{script.Name}\" on team {team.Name}: {team.Name} gets a script member named {script.Name} with its own setting values, " +
                               $"triggers, saved values and runs, and {team.Name}'s agents may run it.\n" +
                               (script.SavedCommit is null ? "It has no saved version yet: nothing runs it there until it is saved."
                                   : $"It runs the script's saved version (now {Short(script.SavedCommit)}; a later save is what every team runs from then on).");
                    return new ScriptToolYes(plan, string.Join('\n', name, team.Id, script.Id, script.SavedCommit));
                }
                case ScriptDisable:
                {
                    var use = await UseAsync(args, ct, teamRequired: true);
                    var triggers = (await bus.TriggersAsync(use.TeamId, ct)).Count(x => x.MemberId == use.MemberId);
                    var plan = $"Disable the script \"{use.Name}\" on team {use.Team}: {use.Team}'s script member {use.Member} is removed with its {triggers} trigger(s), its setting values, " +
                               $"its saved values and its run history on {use.Team}. Its data folder stays on disk. The script itself, its files and its other teams stay.";
                    return new ScriptToolYes(plan, string.Join('\n', name, use.Id, triggers));
                }
                case ScriptTriggerSet:
                {
                    var t = await TriggerPlanAsync(args, ct);
                    return t.NeedsYes ? new ScriptToolYes(t.Plan, t.Key) : null;
                }
                case ScriptSettingsSet:
                {
                    var s = await SettingsPlanAsync(args, ct);
                    var lines = new List<string>();
                    if (s.Values is not null) lines.Add($"Setting values: {s.Values.ToJsonString(Plain)} (now {Services.Store.Settings(s.Use.MemberId).ToJsonString(Plain)})");
                    if (s.SetTimeout) lines.Add($"Timeout: {TimeoutText(s.TimeoutMin)} (now {TimeoutText(s.Use.TimeoutMin)})");
                    if (s.MaxTells is { } tells) lines.Add($"Most tells per run: {tells} (now {s.Use.MaxTells})");
                    var plan = $"Change team {s.Use.Team}'s settings of the script \"{s.Use.Name}\"; its next runs on {s.Use.Team} use them.\n" + string.Join('\n', lines);
                    return new ScriptToolYes(plan, string.Join('\n', name, s.Use.Id, s.Values?.ToJsonString(), s.SetTimeout, s.TimeoutMin, s.MaxTells));
                }
                case IntegrationActionAllow:
                {
                    var op = await ActionToAllowAsync(args, ct);
                    if (op.Decision == Integrations.Decisions.Allow) return null; // allowed already: answered without a yes
                    var plan = $"Allow the action {op.Action} of the API {op.Api} for team {op.Team}: {op.Method.ToUpperInvariant()} {op.Route}" +
                               (op.Summary.Trim().Length > 0 ? $" ({op.Summary.Trim()})" : "") + ".\n" +
                               $"Now it is \"{op.Decision}\" for {op.Team}. One team rule is added (as the rule editor in Settings > Integrations writes it): " +
                               $"{op.Team}'s scripts, and its agents, may then call {op.Action} without asking each time. Other teams keep their own rules.";
                    return new ScriptToolYes(plan, string.Join('\n', name, op.TeamId, op.Api, op.Action, op.Method, op.Route, op.Decision));
                }
                default:
                    return null;
            }
        }
        catch (Exception e) when (IsScriptFault(e)) { throw new ArgumentException("refused: " + e.Message); }
    }

    /// <summary>
    /// Runs one script tool and answers its text. It does not ask for the person's yes: the caller checks
    /// <see cref="YesNeededAsync"/> (and its own refusals) first, and calls a tool that needs a yes as an actor that carries
    /// it. A refused RPC surfaces as its <c>RpcException</c>; a bad argument or a script problem as an <see cref="ArgumentException"/>.
    /// </summary>
    /// <param name="placeOnly">For script_paused: only where the run is paused, not its stack or values (a turn that did not start at this computer).</param>
    public async Task<string> CallAsync(string name, JsonObject args, CancellationToken ct, bool placeOnly = false)
    {
        try
        {
            return name switch
            {
                ScriptPaused => await PausedAsync(args, placeOnly, ct),
                ScriptsList => await ListAsync(args, ct),
                ScriptGet => await GetAsync(args, ct),
                ScriptRuns => await RunsAsync(args, ct),
                ScriptRunGet => RunGet(args),
                ScriptCheck => await CheckAsync(args, ct),
                ScriptWrite => await WriteAsync(args, ct),
                ScriptTestRun => await TestRunAsync(args, ct),
                ScriptCreate => await CreateAsync(args, ct),
                ScriptSave => await SaveAsync(args, ct),
                ScriptRun => await RunAsync(args, ct),
                ScriptTriggerSet => await TriggerSetAsync(args, ct),
                ScriptSettingsSet => await SettingsSetAsync(args, ct),
                ScriptEnable => await EnableAsync(args, ct),
                ScriptDisable => await DisableAsync(args, ct),
                IntegrationActionAllow => await ActionAllowAsync(args, ct),
                _ => throw new ArgumentException($"unknown tool: {name}"),
            };
        }
        catch (Exception e) when (IsScriptFault(e)) { throw new ArgumentException("refused: " + e.Message); }
    }

    private static bool IsScriptFault(Exception e) => e is ScriptProblem or GitException or IOException or UnauthorizedAccessException;

    // ------------------------------------------------------------------ reads

    private async Task<string> ListAsync(JsonObject args, CancellationToken ct)
    {
        var team = Optional(args, "team") is { } t ? await TeamAsync(t, ct) : null;
        var store = Services.Store;
        var enabled = team is null ? null : store.UsesOfTeam(team.Id).Select(u => u.ScriptId).ToHashSet();
        var all = store.List().Where(s => enabled is null || enabled.Contains(s.Id)).ToList();
        if (all.Count == 0) return team is null ? "There are no scripts yet." : $"{team.Name} has no scripts enabled.";
        var sb = new StringBuilder();
        foreach (var s in all)
        {
            var uses = store.UsesOf(s.Id);
            var last = store.RunsOfScript(s.Id, 1).FirstOrDefault();
            sb.Append("- ").Append(s.Name).Append(" (key ").Append(s.Key).Append("): ").Append(OneLine(s.Description.Length > 0 ? s.Description : "no description")).Append('.');
            sb.Append(uses.Count == 0 ? " Used by no team (not enabled anywhere: nothing runs it)." : $" Used by {TeamsText(uses)}.");
            sb.Append(s.SavedCommit is null ? " Not saved yet (working files only: nothing runs it but a Test run)." : $" Saved (version {Short(s.SavedCommit)}).");
            if (uses.Where(u => Services.Runner.IsRunning(u.Id)).ToList() is { Count: > 0 } going) sb.Append($" Running now on {TeamsText(going)}.");
            sb.Append(last is null ? " No runs yet." : string.Create(CultureInfo.InvariantCulture,
                $" Last run {last.Id} ({last.Team}): {last.Status}{(last.Reason is { } r ? " (" + OneLine(r) + ")" : "")}, started {last.StartedAt}."));
            sb.Append('\n');
        }
        return sb.ToString().TrimEnd();
    }

    private async Task<string> GetAsync(JsonObject args, CancellationToken ct)
    {
        var t = await TargetAsync(args, ct);
        var script = t.Script;
        var folders = Services.Folders;
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"{script.Name} (key {script.Key}): {(script.Description.Length > 0 ? script.Description : "no description")}\n");
        sb.Append(t.Uses.Count == 0 ? "used by: no team (it is not enabled on any team: nothing runs it; script_enable enables it on one)\n"
            : $"used by: {string.Join(", ", t.Uses.Select(u => $"{u.Team} (member {u.Member}{(Services.Runner.IsRunning(u.Id) ? ", running now" : "")})"))}\n");
        var unsaved = await folders.HasUnsavedAsync(script.Key, ct);
        sb.Append(script.SavedCommit is null ? "saved: no (working files only)\n"
            : $"saved: yes, version {Short(script.SavedCommit)}; the working files {(unsaved ? "differ from it (unsaved changes)" : "are the same")}\n");
        if (t.Use is { } use)
        {
            sb.Append(CultureInfo.InvariantCulture, $"on {use.Team}: timeout: {TimeoutText(use.TimeoutMin)}; most tells per run: {use.MaxTells}\n");
            sb.Append("on ").Append(use.Team).Append(": setting values: ").Append(Services.Store.Settings(use.MemberId).ToJsonString(Plain)).Append('\n');
        }
        else if (t.Uses.Count > 1) sb.Append("setting values and limits are each team's own: give 'team' to read one team's\n");
        try
        {
            var manifest = ScriptManifest.Parse(folders.Read(script.Key, ScriptManifest.File));
            sb.Append("script.json as read: ").Append(JsonNode.Parse(manifest.ToJson())!.ToJsonString(Plain)).Append('\n');
        }
        catch (ScriptProblem e) { sb.Append("script.json does not read: ").Append(e.Message).Append('\n'); }
        var files = folders.Files(script.Key);
        sb.Append("files:\n");
        foreach (var f in files) sb.Append(f.Folder ? $"- {f.Path}/\n" : string.Create(CultureInfo.InvariantCulture, $"- {f.Path} ({f.Size} bytes)\n"));
        var left = MaxFileChars;
        foreach (var path in Strings(args, "files"))
        {
            if (left <= 0)
            {
                sb.Append(CultureInfo.InvariantCulture, $"--- {path}: not shown (the {MaxFileChars} characters of one call are used up; ask for it in another call)\n");
                continue;
            }
            string text;
            try { text = folders.Read(script.Key, path); }
            catch (ScriptProblem e)
            {
                sb.Append("--- ").Append(path).Append(": ").Append(e.Message).Append('\n');
                continue;
            }
            var shown = text.Length <= left ? text : text[..left];
            left -= shown.Length;
            sb.Append("--- ").Append(path).Append(shown.Length < text.Length ? string.Create(CultureInfo.InvariantCulture, $" (the first {shown.Length} of {text.Length} characters)") : "").Append(" ---\n");
            sb.Append(shown);
            if (!shown.EndsWith('\n')) sb.Append('\n');
        }
        return sb.ToString().TrimEnd();
    }

    private async Task<string> RunsAsync(JsonObject args, CancellationToken ct)
    {
        var t = await TargetAsync(args, ct);
        var limit = (int)Math.Clamp(Long(args, "limit") ?? 10, 1, 50);
        var runs = t.Use is { } use ? Services.Store.Runs(use.Id, limit) : Services.Store.RunsOfScript(t.Script.Id, limit);
        if (runs.Count == 0) return $"{t.Label} has no runs yet.";
        return string.Join('\n', runs.Select(r => string.Create(CultureInfo.InvariantCulture,
            $"- run {r.Id} as {r.Team}: {r.Status} ({(r.Test ? "a Test run of the working files" : r.Working ? "the working files" : "the saved version " + Short(r.Commit))}), " +
            $"started by {r.StartedBy} at {r.StartedAt}{(r.EndedAt is { } end ? ", ended " + end : "")}{(r.Reason is { } why ? ": " + OneLine(why) : "")}")));
    }

    private string RunGet(JsonObject args)
    {
        var id = Long(args, "id") ?? throw new ArgumentException("'id' is required");
        var run = Services.Store.Run(id) ?? throw new ArgumentException(Services.Store.NoRunText(id));
        var script = Services.Store.Get(run.ScriptId);
        return Outcome(script?.Name ?? "a deleted script", run, waited: false);
    }

    /// <summary>The script's breakpoints and, when its Debug run is paused, the pause (<see cref="ScriptDebugText"/>).</summary>
    private async Task<string> PausedAsync(JsonObject args, bool placeOnly, CancellationToken ct)
    {
        var t = await TargetAsync(args, ct);
        var script = t.Script;
        var breakpoints = ScriptDebugText.Breakpoints(Services.Store.Breakpoints(script.Id));
        var session = t.Use is { } use && Optional(args, "team") is not null ? Services.Runner.DebugOfUse(use.Id) : Services.Runner.DebugOfScript(script.Id);
        if (session is null)
            return $"{script.Name} has no Debug run going{(t.Uses.Any(u => Services.Runner.IsRunning(u.Id)) ? " (the run that goes now is not a Debug run)" : "")}. " +
                   $"The person starts one with Debug on the Scripts page.\n{breakpoints}";
        if (session.Paused is not { } paused)
            return string.Create(CultureInfo.InvariantCulture, $"{script.Name}'s Debug run {session.RunId} is going, not paused.\n{breakpoints}");
        if (placeOnly)
            return $"{script.Name}: {ScriptDebugText.Place(session, paused)}\nIts call stack and values are read at the computer itself.\n{breakpoints}";
        var frame = Long(args, "frame") is { } f ? (int?)f : null;
        return $"{script.Name}: {await ScriptDebugText.PausedAsync(session, paused, frame, Optional(args, "open"), ct)}\n{breakpoints}";
    }

    private async Task<string> CheckAsync(JsonObject args, CancellationToken ct)
    {
        var t = await TargetAsync(args, ct);
        var problems = Problems(t);
        return problems.Count == 0 ? $"ok: {t.Script.Name}'s working files have no problems; they can be saved." : ProblemsText(t.Script, problems);
    }

    /// <summary>
    /// What a save of the working files would refuse: what is wrong with the files, and for each team that uses the
    /// script (the one team a call names, when it names one) an integration script.json lists that the team lacks.
    /// </summary>
    private IReadOnlyList<ScriptProblem> Problems(Target t)
    {
        var folder = Services.Folders.FolderOf(t.Script.Key);
        var problems = ScriptChecks.Check(folder).ToList();
        foreach (var (use, missing) in Breaks(t.Script, t.Named is { } one ? [one] : t.Uses))
            problems.AddRange(missing.Select(integration => new ScriptProblem($"{use.Team} has no integration '{integration}'", ScriptManifest.File)));
        return problems;
    }

    /// <summary>The teams among <paramref name="uses"/> that lack an integration the working script.json lists, each with what it lacks.</summary>
    private List<(ScriptUse Use, List<string> Missing)> Breaks(ScriptRow script, IEnumerable<ScriptUse> uses) =>
        ManifestOf(script) is not { } manifest ? []
            : [.. uses.Select(u => (u, manifest.Integrations.Where(i => !Services.TeamHasIntegration(u.Team, i)).ToList())).Where(b => b.Item2.Count > 0)];

    /// <summary>What script_save answers instead of saving when the save would leave teams without an integration the script names.</summary>
    private static string BreaksText(ScriptRow script, IEnumerable<(string Team, IEnumerable<string> Missing)> breaks) =>
        $"not saved: this save would break {script.Name} on " +
        string.Join("; ", breaks.Select(b => $"{b.Team} (it has no integration {string.Join(", ", b.Missing.Select(i => $"'{i}'"))})")) +
        ". Nothing was changed. Either give the team the integration, take it out of the script, or disable the script on that team first (script_disable) and save again.";

    private static string ProblemsText(ScriptRow script, IReadOnlyList<ScriptProblem> problems) =>
        $"{script.Name}'s working files have {problems.Count} problem(s); they cannot be saved until each is fixed:\n" +
        string.Join('\n', problems.Select(p => $"- {p.File ?? "(the script)"}{(p.Line is { } line ? ":" + line.ToString(CultureInfo.InvariantCulture) : "")}: {p.Message}"));

    // ------------------------------------------------------------------ working files and runs

    private async Task<string> WriteAsync(JsonObject args, CancellationToken ct)
    {
        var t = await TargetAsync(args, ct);
        var script = t.Script;
        var files = Files(args, "files");
        var delete = Strings(args, "delete");
        if (files.Count == 0 && delete.Count == 0) throw new ArgumentException("give 'files' (each path with its text) or 'delete' (paths)");
        if (Services.CodeConciergeWorking(script.Id))
            throw new ArgumentException($"refused: the code concierge is working on {script.Name}, and its working files are that turn's until it ends. " +
                                        "Wait for the turn to end, or ask the person to stop it in the script's Code concierge pane, then call script_write again. Nothing was changed.");
        var folders = Services.Folders;
        var done = new List<string>();
        try
        {
            foreach (var (path, text) in files)
            {
                folders.Write(script.Key, path, text);
                done.Add("wrote " + path);
            }
            foreach (var path in delete)
            {
                folders.DeleteFile(script.Key, path);
                done.Add("deleted " + path);
            }
        }
        catch (ScriptProblem e)
        {
            throw new ArgumentException($"refused: {e.Message}. {(done.Count == 0 ? "Nothing was changed." : "Done before it: " + string.Join(", ", done) + ".")}");
        }
        return $"ok: {string.Join(", ", done)} in the working files of {script.Name}. " +
               (script.SavedCommit is null ? "It is not saved yet: nothing runs it but a Test run." : "Its saved version is unchanged: triggers, tells and agents run that one until the person says yes to a save.");
    }

    private async Task<string> TestRunAsync(JsonObject args, CancellationToken ct)
    {
        var use = await UseAsync(args, ct);
        var input = args["input"] is { } given ? Node(given, "input") : new JsonObject { ["kind"] = "person" };
        // Who started it is kept, so the run's list says so: the Concierge, or the paired program by its name.
        var by = Provenance.Actor.Current?.Client is { } program ? "test:program:" + program : "test:concierge";
        var start = Services.Runner.Start(use.Id, by, input, new ScriptRunOptions(Test: true, Working: true, Settings: Obj(args, "settings"), TellReplies: Obj(args, "tell_replies")));
        return await StartedAsync(use, start, ct);
    }

    private async Task<string> RunAsync(JsonObject args, CancellationToken ct)
    {
        var use = await UseAsync(args, ct);
        var who = Provenance.Actor.Current;
        var trigger = new JsonObject { ["kind"] = "person", ["input"] = args["input"] is { } given ? Node(given, "input") : null };
        var start = Services.Runner.Start(use.Id, who?.Client is { } program ? "program:" + program : "concierge", trigger);
        return "ok: started a live run. " + await StartedAsync(use, start, ct);
    }

    /// <summary>Waits for a run just started (up to <see cref="ScriptServices.RunWait"/>) and gives its outcome; a run that did not start is refused with why.</summary>
    private async Task<string> StartedAsync(ScriptUse script, ScriptStart start, CancellationToken ct)
    {
        if (!start.Started || start.RunId is not { } runId)
            throw new ArgumentException(start.Reason == ScriptRunner.AlreadyRunning
                ? $"refused: {script.Name} is running on {script.Team} now; one run of a script goes at a time on a team. Read it with script_runs. Nothing was started."
                : $"refused: {script.Name} did not start: {start.Reason}");
        var store = Services.Store;
        var until = DateTime.UtcNow + Services.RunWait;
        while (store.Run(runId) is { Status: ScriptRunStatus.Running } && DateTime.UtcNow < until)
            await Task.Delay(TimeSpan.FromMilliseconds(200), ct);
        return Outcome(script.Name, store.Run(runId)!, waited: true);
    }

    private static string Outcome(string script, ScriptRunRow run, bool waited)
    {
        var kind = run.Test ? "Test run" : "run";
        var sb = new StringBuilder();
        if (run.Status == ScriptRunStatus.Running)
            sb.Append(CultureInfo.InvariantCulture, $"{script}: {kind} {run.Id} is still going{(waited ? " after the wait" : "")}. Read it later with script_run_get (id {run.Id}); do not start it again.");
        else
            sb.Append(CultureInfo.InvariantCulture, $"{script}: {kind} {run.Id} {run.Status}{(run.Reason is { } r ? ": " + r : "")}.");
        if (run.Test) sb.Append(" Tells, host tasks and changing integration calls were simulated.");
        if (run.Result is { } result) sb.Append("\nResult: ").Append(result.ToJsonString(Plain));
        var tail = Tail(run.Log, 40, 6000);
        if (tail.Length > 0) sb.Append("\nLast lines of its output:\n").Append(tail);
        return sb.ToString();
    }

    // ------------------------------------------------------------------ changes that need the person's yes

    private sealed record CreatePlan(TeamSummary? Team, string Name, string Description, IReadOnlyList<(string Path, string Text)> Files);

    private async Task<CreatePlan> CreatePlanAsync(JsonObject args, CancellationToken ct)
    {
        var team = Optional(args, "team") is { } on ? await TeamAsync(on, ct) : null;
        var name = Required(args, "name").Trim();
        if (name.Length > 80) throw new ArgumentException("refused: a script needs a name of at most 80 characters. Nothing was made.");
        if (Services.Store.List().FirstOrDefault(s => Same(s.Name, name)) is { } taken)
            throw new ArgumentException($"refused: there is already a script named {taken.Name}" +
                                        (team is not null && Services.Store.UseOf(taken.Id, team.Id) is null ? $" (enable it on {team.Name} with script_enable)" : "") +
                                        ". Change it with script_write, or pick another name. Nothing was made.");
        if (team is not null && (await bus.AgentCardsAsync(team.Id, ct)).Any(c => Same(c.Member.Name, name)))
            throw new ArgumentException($"refused: {team.Name} already has a member named {name}, and a script enabled on a team is a member of it: pick another name. Nothing was made.");
        return new CreatePlan(team, name, (Optional(args, "description") ?? "").Trim(), Files(args, "files"));
    }

    private async Task<string> CreateAsync(JsonObject args, CancellationToken ct)
    {
        var c = await CreatePlanAsync(args, ct);
        var made = await ui("scripts.create", new JsonObject { ["teamId"] = c.Team?.Id, ["name"] = c.Name, ["description"] = c.Description }, ct) as JsonObject
                   ?? throw new ArgumentException("refused: the script was not made");
        var script = Services.Store.Get(made["id"]!.GetValue<long>())!;
        var skipped = new List<string>();
        foreach (var (path, text) in c.Files)
        {
            try { Services.Folders.Write(script.Key, path, text); }
            catch (ScriptProblem e) { skipped.Add($"{path}: {e.Message}"); }
        }
        var files = Services.Folders.Files(script.Key).Where(f => !f.Folder).Select(f => f.Path);
        return $"ok: created the script \"{script.Name}\" {(c.Team is { } on ? $"and enabled it on team {on.Name}" : "(no team uses it yet)")} with unsaved working files ({string.Join(", ", files)})." +
               (skipped.Count > 0 ? $" Not written: {string.Join("; ", skipped)}." : "") +
               " Nothing runs it until it is saved. Tell the person it is on the Scripts page. Next: script_check, " +
               (c.Team is null ? "script_enable on a team (a Test run needs one), " : "") + "script_test_run, then script_save.";
    }

    private async Task<string> SaveAsync(JsonObject args, CancellationToken ct)
    {
        var t = await TargetAsync(args, ct);
        var script = t.Script;
        var problems = ScriptChecks.Check(Services.Folders.FolderOf(script.Key));
        if (problems.Count > 0) return "not saved. " + ProblemsText(script, problems);
        if (Breaks(script, t.Uses) is { Count: > 0 } broken)
            return BreaksText(script, broken.Select(b => (b.Use.Team, (IEnumerable<string>)b.Missing)));
        if (!await Services.Folders.HasUnsavedAsync(script.Key, ct))
            return $"nothing to save: the working files of {script.Name} are its saved version {Short(script.SavedCommit)} already.";
        var saved = await ui("scripts.save", new JsonObject { ["id"] = script.Id }, ct) as JsonObject ?? [];
        if (saved["saved"] is JsonValue v && v.TryGetValue<bool>(out var ok) && ok)
            return $"ok: saved {script.Name} as version {Short(saved["commit"]?.GetValue<string>())}: " +
                   (t.Uses.Count == 0 ? "no team uses it yet, so nothing runs it until it is enabled on one (script_enable)."
                       : $"on {TeamsText(t.Uses)}, its triggers, tells to it and the team's agents run this version.");
        if (saved["breaks"] is JsonArray { Count: > 0 } breaks)
            return BreaksText(script, breaks.Select(b => (b?["team"]?.ToString() ?? "?", (b?["integrations"] as JsonArray ?? []).Select(i => i?.ToString() ?? "?"))));
        return "not saved: " + (saved["problems"]?.ToJsonString(Plain) ?? "the save was refused");
    }

    private sealed record SettingsPlan(ScriptUse Use, JsonObject? Values, bool SetTimeout, int? TimeoutMin, int? MaxTells);

    private async Task<SettingsPlan> SettingsPlanAsync(JsonObject args, CancellationToken ct)
    {
        var use = await UseAsync(args, ct);
        var values = Obj(args, "values");
        var timeout = Long(args, "timeout_min");
        var tells = Long(args, "max_tells");
        if (values is null && timeout is null && tells is null) throw new ArgumentException("give 'values', 'timeout_min' or 'max_tells'");
        return new SettingsPlan(use, values, timeout is not null, timeout is null or 0 ? null : checked((int)timeout.Value), tells is { } n ? checked((int)n) : null);
    }

    private async Task<string> SettingsSetAsync(JsonObject args, CancellationToken ct)
    {
        var s = await SettingsPlanAsync(args, ct);
        var p = new JsonObject { ["id"] = s.Use.ScriptId, ["teamId"] = s.Use.TeamId };
        if (s.Values is not null) p["values"] = s.Values.DeepClone();
        if (s.SetTimeout) p["timeoutMin"] = s.TimeoutMin;
        if (s.MaxTells is { } tells) p["maxTells"] = tells;
        await ui("scripts.settings", p, ct);
        var now = Services.Store.Use(s.Use.Id)!;
        return $"ok: {now.Team}/{now.Name}: setting values {Services.Store.Settings(now.MemberId).ToJsonString(Plain)}; timeout {TimeoutText(now.TimeoutMin)}; most tells per run {now.MaxTells}.";
    }

    // ------------------------------------------------------------------ enabling and disabling on a team

    /// <summary>The team and the script a script_enable call names; refused (nothing changed) when the script is enabled there already or the team lacks an integration it names.</summary>
    private async Task<(TeamSummary Team, ScriptRow Script)> EnablePlanAsync(JsonObject args, CancellationToken ct)
    {
        var team = await TeamAsync(Required(args, "team"), ct);
        var script = ScriptOf(Required(args, "script"), null);
        if (Services.Store.UseOf(script.Id, team.Id) is not null)
            throw new ArgumentException($"refused: {script.Name} is already enabled on {team.Name}. Nothing was changed.");
        if (ManifestOf(script) is { } manifest && manifest.Integrations.Where(i => !Services.TeamHasIntegration(team.Name, i)).ToList() is { Count: > 0 } missing)
            throw new ArgumentException($"refused: {team.Name} has no integration {string.Join(", ", missing.Select(m => $"'{m}'"))}, which {script.Name} calls. " +
                                        $"Give {team.Name} the integration first. Nothing was changed.");
        if ((await bus.AgentCardsAsync(team.Id, ct)).Any(c => Same(c.Member.Name, script.Name)))
            throw new ArgumentException($"refused: {team.Name} already has a member named {script.Name}, and a script enabled on a team is a member of it. Nothing was changed.");
        return (team, script);
    }

    private async Task<string> EnableAsync(JsonObject args, CancellationToken ct)
    {
        var (team, script) = await EnablePlanAsync(args, ct);
        await ui("scripts.enable", new JsonObject { ["id"] = script.Id, ["teamId"] = team.Id }, ct);
        return $"ok: enabled {script.Name} on {team.Name}: {team.Name} has a script member for it, with its own setting values, triggers and runs. " +
               (script.SavedCommit is null ? "It is not saved yet: nothing runs it until it is saved." : $"{team.Name}'s agents can run it now; give it a trigger with script_trigger_set.");
    }

    private async Task<string> DisableAsync(JsonObject args, CancellationToken ct)
    {
        var use = await UseAsync(args, ct, teamRequired: true);
        await ui("scripts.disable", new JsonObject { ["id"] = use.ScriptId, ["teamId"] = use.TeamId }, ct);
        var left = Services.Store.UsesOf(use.ScriptId);
        return $"ok: disabled {use.Name} on {use.Team}: its member, triggers, setting values, saved values and run history there are gone. " +
               (left.Count == 0 ? "No team uses the script now; it stays on the Scripts page." : $"It is still used by {TeamsText(left)}.");
    }

    // ------------------------------------------------------------------ a script's trigger

    /// <summary>
    /// What a script_trigger_set call would save: the triggers.save parameters, the draft they read as, the trigger it changes
    /// (with id), whether it needs the person's yes, the plan and the key the yes is bound to. Refuses (nothing saved) an
    /// unknown script and an id that is not one of this script's triggers.
    /// </summary>
    private sealed record TriggerPlan(ScriptUse Script, JsonObject Save, TriggerDraft Draft, TriggerRow? Existing, bool NeedsYes, string When, string Plan, string Key);

    private async Task<TriggerPlan> TriggerPlanAsync(JsonObject args, CancellationToken ct)
    {
        var script = await UseAsync(args, ct);
        var id = Long(args, "id");
        TriggerRow? existing = null;
        if (id is { } tid)
        {
            existing = (await bus.TriggersAsync(script.TeamId, ct)).FirstOrDefault(t => t.Id == tid);
            if (existing is null || existing.MemberId != script.MemberId)
                throw new ArgumentException($"refused: trigger {tid} is not one of {script.Team}/{script.Name}'s triggers. Nothing was saved.");
        }
        var schedule = Obj(args, "schedule") ?? throw new ArgumentException("'schedule' is required: an object with kind and the fields that kind takes");
        var save = ScriptTriggerSchedules.Save(schedule);
        if (id is { } saveId) save["id"] = saveId;
        save["memberId"] = script.MemberId;
        save["name"] = Required(args, "name").Trim();
        save["instruction"] = ""; // a script is told nothing: the fire's details are its run's trigger
        save["enabled"] = Flag(args, "enabled") ?? true;
        save["onlyWhenIdle"] = existing?.OnlyWhenIdle ?? true;
        if (existing is not null) save["wakeManager"] = existing.WakeManager;

        TriggerDraft draft;
        try { draft = Ui.UiRpc.TriggerDraftOf(save); }
        catch (FormatException) { throw new ArgumentException("schedule.fireAt is not a time: give it in ISO 8601, e.g. 2026-12-01T09:00:00Z"); }

        var scheduleKey = ScriptTriggerSchedules.Key(draft.Schedule, draft.EventName, draft.Watch, existing?.Watch);
        var needsYes = draft.Enabled && (existing is null || !existing.Enabled
                                         || scheduleKey != ScriptTriggerSchedules.Key(existing.Schedule, existing.EventName, existing.Watch, existing.Watch));
        var when = ScriptTriggerSchedules.When(draft);
        var what = existing is null ? "a new trigger" : !existing.Enabled ? $"trigger {existing.Id}, now off" : $"trigger {existing.Id}, its schedule changes";
        var runs = script.SavedCommit is null
            ? "It has no saved version yet: a fire runs nothing until the script is saved, and then whatever version is saved."
            : $"Each fire runs the script's saved version (now {Short(script.SavedCommit)}; a later save is what runs from then on), with the fire's details as its " +
              "trigger: it really tells agents and calls the team's integrations, unattended.";
        var plan = $"Turn on the trigger \"{draft.Name.Trim()}\" of the script \"{script.Name}\" on team {script.Team} ({what}): it fires {when}.\n{runs}";
        var bound = string.Join('\n', ScriptTriggerSet, script.TeamId, script.MemberId, draft.Name.Trim().ToLowerInvariant(), scheduleKey, draft.Enabled, id, script.SavedCommit);
        return new TriggerPlan(script, save, draft, existing, needsYes, when, plan, bound);
    }

    private async Task<string> TriggerSetAsync(JsonObject args, CancellationToken ct)
    {
        var t = await TriggerPlanAsync(args, ct);
        var saved = await ui("triggers.save", t.Save, ct) as JsonObject;
        var id = saved?["id"]?.ToString() ?? t.Existing?.Id.ToString(CultureInfo.InvariantCulture) ?? "?";
        return t.Draft.Enabled
            ? $"ok: saved trigger {id} \"{t.Draft.Name.Trim()}\" of the script {t.Script.Team}/{t.Script.Name}: on, it fires {t.When}."
            : $"ok: saved trigger {id} \"{t.Draft.Name.Trim()}\" of the script {t.Script.Team}/{t.Script.Name}: off, it does not fire until it is turned on.";
    }

    // ------------------------------------------------------------------ allowing an API action

    /// <summary>The API action a call names, checked (unknown API, not on for the team, unknown or gone action, a sign-in action: refused, nothing written).</summary>
    private async Task<Integrations.ApiActionToAllow> ActionToAllowAsync(JsonObject args, CancellationToken ct)
    {
        var team = await TeamAsync(Required(args, "team"), ct);
        var svc = bus.Integrations ?? throw new ArgumentException("refused: the integrations are not available here. Nothing was changed.");
        try { return svc.ActionToAllow(team.Name, Required(args, "integration"), Required(args, "action")); }
        catch (Integrations.ScriptApiRefusedException e) { throw new ArgumentException(e.Message + ". Nothing was changed."); }
    }

    private async Task<string> ActionAllowAsync(JsonObject args, CancellationToken ct)
    {
        var op = await ActionToAllowAsync(args, ct);
        if (op.Decision == Integrations.Decisions.Allow)
            return $"already allowed: {op.Api}'s {op.Action} is already allowed for {op.Team}; nothing was changed.";
        // The rule editor's own save (Settings > Integrations, the API's checklist for this team): one team choice and the rule it owns.
        await ui("integrations.saveChecklist", new JsonObject
        {
            ["name"] = op.Api, ["kind"] = "api", ["teamId"] = op.TeamId,
            ["choices"] = new JsonArray(new JsonObject { ["path"] = op.Action, ["state"] = Integrations.RowStates.Allow }),
        }, ct);
        var now = (await ActionToAllowAsync(args, ct)).Decision;
        if (now != Integrations.Decisions.Allow)
            throw new ArgumentException($"refused: the rule was saved but {op.Api}'s {op.Action} is still \"{now}\" for {op.Team}");
        return $"ok: allowed {op.Api}'s {op.Action} ({op.Method.ToUpperInvariant()} {op.Route}) for {op.Team}: one team rule. " +
               "A script's call of it no longer waits for the person's approval.";
    }

    // ------------------------------------------------------------------ lookups

    private async Task<TeamSummary> TeamAsync(string name, CancellationToken ct)
    {
        var teams = await bus.TeamsAsync(ct);
        return teams.FirstOrDefault(t => Same(t.Name, name))
               ?? throw new ArgumentException($"there is no team '{name}'. Teams: {string.Join(", ", teams.Select(t => t.Name))}");
    }

    /// <summary>
    /// What a call names: the script, every team's use of it, the use of the team the call names (<see cref="Named"/>),
    /// and the use the call means (<see cref="Use"/>: the named team's, or the only one when exactly one team uses it).
    /// </summary>
    private sealed record Target(ScriptRow Script, IReadOnlyList<ScriptUse> Uses, ScriptUse? Named)
    {
        public ScriptUse? Use => Named ?? (Uses.Count == 1 ? Uses[0] : null);
        public string Label => Use is { } u ? $"{u.Team}/{Script.Name}" : Script.Name;
    }

    /// <summary>
    /// The script a call names, by its key, else its name (any case). With a team, a script enabled on that team is
    /// meant first: two scripts may share a name. A name that fits more than one script is refused with their keys.
    /// </summary>
    private ScriptRow ScriptOf(string name, TeamSummary? team)
    {
        var store = Services.Store;
        var all = store.List();
        if (team is not null)
        {
            var on = store.UsesOfTeam(team.Id);
            if ((on.FirstOrDefault(u => Same(u.Name, name)) ?? on.FirstOrDefault(u => Same(u.Key, name))) is { } use) return store.Get(use.ScriptId)!;
        }
        if (all.FirstOrDefault(s => Same(s.Key, name)) is { } byKey) return byKey;
        var named = all.Where(s => Same(s.Name, name)).ToList();
        return named.Count switch
        {
            1 => named[0],
            0 => throw new ArgumentException($"there is no script named '{name}'. Scripts: {(all.Count == 0 ? "none" : string.Join(", ", all.Select(s => s.Name)))}."),
            _ => throw new ArgumentException($"more than one script is named '{name}': give its key instead ({string.Join(", ", named.Select(s => s.Key))})."),
        };
    }

    /// <summary>The script a call names with its teams; a team the call names must use it.</summary>
    private async Task<Target> TargetAsync(JsonObject args, CancellationToken ct)
    {
        var team = Optional(args, "team") is { } t ? await TeamAsync(t, ct) : null;
        var script = ScriptOf(Required(args, "script"), team);
        var uses = Services.Store.UsesOf(script.Id);
        ScriptUse? named = null;
        if (team is not null)
            named = uses.FirstOrDefault(u => u.TeamId == team.Id)
                    ?? throw new ArgumentException($"{script.Name} is not enabled on {team.Name}. " +
                                                   (uses.Count == 0 ? "No team uses it yet: enable it on one with script_enable." : $"It is used by {TeamsText(uses)}."));
        return new Target(script, uses, named);
    }

    /// <summary>
    /// The team's use a call means: the script's use by the team it names, or its only use when it names none and one
    /// team uses the script. Refused when no team uses it, or several do and none is named.
    /// </summary>
    private async Task<ScriptUse> UseAsync(JsonObject args, CancellationToken ct, bool teamRequired = false)
    {
        if (teamRequired) Required(args, "team");
        var t = await TargetAsync(args, ct);
        if (t.Use is { } use) return use;
        throw new ArgumentException(t.Uses.Count == 0
            ? $"refused: {t.Script.Name} is not enabled on any team, and a run, its settings and its triggers are a team's. Enable it on a team first (script_enable). Nothing was done."
            : $"refused: {t.Script.Name} is used by {TeamsText(t.Uses)}: say which with 'team'. Nothing was done.");
    }

    private static string TeamsText(IReadOnlyList<ScriptUse> uses) =>
        uses.Count == 1 ? $"team {uses[0].Team}" : "teams " + string.Join(", ", uses.Select(u => u.Team));

    private ScriptManifest? ManifestOf(ScriptRow s)
    {
        try { return ScriptManifest.Parse(Services.Folders.Read(s.Key, ScriptManifest.File)); }
        catch (ScriptProblem) { return null; }
    }

    /// <summary>What a script's working files hold, as one value: any change to a file's path or bytes gives another.</summary>
    private string WorkingFingerprint(ScriptRow s)
    {
        var folder = Services.Folders.FolderOf(s.Key);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var f in Services.Folders.Files(s.Key).Where(f => !f.Folder).OrderBy(f => f.Path, StringComparer.Ordinal))
        {
            var bytes = File.ReadAllBytes(Path.Combine(folder, f.Path.Replace('/', Path.DirectorySeparatorChar)));
            hash.AppendData(Encoding.UTF8.GetBytes($"{f.Path}\0{bytes.Length}\0"));
            hash.AppendData(bytes);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static string Fingerprint(IEnumerable<(string Path, string Text)> files)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (path, text) in files.OrderBy(f => f.Path, StringComparer.Ordinal))
            hash.AppendData(Encoding.UTF8.GetBytes($"{path}\0{text.Length}\0{text}"));
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    // ------------------------------------------------------------------ text

    private static string Short(string? commit) => commit is null ? "none" : commit.Length > 7 ? commit[..7] : commit;

    private static string TimeoutText(int? minutes) => minutes is { } m ? (m == 1 ? "1 minute" : $"{m} minutes") : "none";

    private static string Tail(string log, int lines, int chars)
    {
        var all = log.Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
        var tail = string.Join('\n', all.Skip(Math.Max(0, all.Length - lines)));
        return tail.Length > chars ? tail[^chars..] : tail;
    }

    private static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    private static string OneLine(string text)
    {
        var line = text.ReplaceLineEndings(" ").Trim().TrimEnd('.');
        return line.Length > 200 ? line[..199] + "…" : line;
    }

    private static readonly JsonSerializerOptions Plain = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // ------------------------------------------------------------------ arguments

    private static string Required(JsonObject args, string name) => Optional(args, name) ?? throw new ArgumentException($"'{name}' is required");

    private static string? Optional(JsonObject args, string name) =>
        args[name] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;

    /// <summary>A whole number given as any JSON number type or as text.</summary>
    private static long? Long(JsonObject args, string name) =>
        args[name] is JsonValue v ? (Ipc.RpcArgs.WholeNumber(v, out var i) ? i : v.TryGetValue<string>(out var s) && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var j) ? j : null) : null;

    /// <summary>A flag given as a JSON boolean or as text ("true" / "false"); null when absent.</summary>
    private static bool? Flag(JsonObject args, string name) => args[name] switch
    {
        null => null,
        JsonValue v when v.TryGetValue<bool>(out var b) => b,
        JsonValue v when v.TryGetValue<string>(out var s) && bool.TryParse(s, out var c) => c,
        _ => throw new ArgumentException($"'{name}' must be true or false"),
    };

    /// <summary>A value given as JSON, or as JSON text (a model sends either).</summary>
    private static JsonNode Node(JsonNode given, string name) =>
        given is JsonValue v && v.TryGetValue<string>(out var s) && s.TrimStart().StartsWith('{') ? Parse(s, name) ?? given.DeepClone() : given.DeepClone();

    /// <summary>An object argument given as an object or as JSON text.</summary>
    private static JsonObject? Obj(JsonObject args, string name) => args[name] switch
    {
        null => null,
        JsonObject o => (JsonObject)o.DeepClone(),
        JsonValue v when v.TryGetValue<string>(out var s) && string.IsNullOrWhiteSpace(s) => null,
        JsonValue v when v.TryGetValue<string>(out var s) => Parse(s, name) as JsonObject ?? throw new ArgumentException($"'{name}' must be an object"),
        _ => throw new ArgumentException($"'{name}' must be an object"),
    };

    /// <summary>A list of paths given as a list, as JSON text of one, or as one path.</summary>
    private static IReadOnlyList<string> Strings(JsonObject args, string name)
    {
        var node = args[name] is JsonValue v && v.TryGetValue<string>(out var s)
            ? (string.IsNullOrWhiteSpace(s) ? null : s.TrimStart().StartsWith('[') ? Parse(s, name) : new JsonArray(s.Trim()))
            : args[name];
        if (node is null) return [];
        if (node is not JsonArray list || list.Any(i => i is not JsonValue x || !x.TryGetValue<string>(out _)))
            throw new ArgumentException($"'{name}' must be a list of paths");
        if (list.Count > MaxFilesPerCall) throw new ArgumentException($"'{name}' takes at most {MaxFilesPerCall} paths in one call");
        return [.. list.Select(i => i!.GetValue<string>())];
    }

    /// <summary>Files given as an object of path to text.</summary>
    private static IReadOnlyList<(string Path, string Text)> Files(JsonObject args, string name)
    {
        var o = Obj(args, name);
        if (o is null) return [];
        if (o.Count > MaxFilesPerCall) throw new ArgumentException($"'{name}' takes at most {MaxFilesPerCall} files in one call");
        var files = new List<(string, string)>();
        foreach (var (path, text) in o)
            files.Add((path, text is JsonValue v && v.TryGetValue<string>(out var content) ? content : throw new ArgumentException($"'{name}': the file {path} needs its text")));
        return files;
    }

    private static JsonNode? Parse(string text, string name)
    {
        try { return JsonNode.Parse(text); }
        catch (JsonException e) { throw new ArgumentException($"'{name}' is not valid JSON: {e.Message}"); }
    }

    // ------------------------------------------------------------------ definitions

    private sealed record Param(string Name, JsonObject Schema, bool Required);

    private static Param P(string name, string type, string description, bool required) =>
        new(name, new JsonObject { ["type"] = type, ["description"] = description }, required);

    private static Param PAny(string name, string description) => new(name, new JsonObject { ["description"] = description }, false);

    private static Param Script() => P("script", "string", "The script's name or key.", true);

    /// <summary>The team, for a tool that works on the script itself: it only picks between scripts of the same name.</summary>
    private static Param Team() => P("team", "string", "A team that uses the script (its name). Optional.", false);

    /// <summary>The team, for a tool that works on one team's use of the script.</summary>
    private static Param UseTeam() => P("team", "string", "The team (its name). May be left out when exactly one team uses the script.", false);

    private static Param Confirm() => P("confirm", "string", "The token, after the person's yes.", false);

    private static JsonObject Tool(string name, string description, params Param[] parameters)
    {
        var properties = new JsonObject();
        foreach (var p in parameters) properties[p.Name] = p.Schema;
        return new JsonObject
        {
            ["name"] = name,
            ["description"] = description,
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = properties,
                ["required"] = new JsonArray(parameters.Where(p => p.Required).Select(p => (JsonNode)JsonValue.Create(p.Name)!).ToArray()),
                ["additionalProperties"] = false,
            },
        };
    }
}
