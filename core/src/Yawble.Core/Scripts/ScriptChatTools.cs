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

    /// <summary>Makes a script, makes working files live, runs live or changes what runs unattended: needs the person's yes to the exact plan.</summary>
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
/// Teams and scripts are given by name. Reads, working-file changes and Test runs work on <see cref="ScriptServices"/>
/// directly. Creating a script, saving one and changing its settings go through the scripts.* calls of the window
/// (<paramref name="ui"/>), which let them pass only under an actor that carries the person's yes; a trigger is saved with
/// triggers.save. The yes itself is the caller's flow: ask <see cref="YesNeededAsync"/> first, then <see cref="CallAsync"/>
/// once the person said yes, acting as an actor with ApprovedBy set.
/// </summary>
public sealed class ScriptChatTools(BusEngine bus, Func<string, JsonObject?, CancellationToken, Task<JsonNode?>> ui)
{
    public const string ScriptsList = "scripts_list", ScriptGet = "script_get", ScriptRuns = "script_runs", ScriptRunGet = "script_run_get",
        ScriptCheck = "script_check", ScriptPaused = "script_paused", ScriptWrite = "script_write", ScriptTestRun = "script_test_run", ScriptCreate = "script_create",
        ScriptSave = "script_save", ScriptRun = "script_run", ScriptTriggerSet = "script_trigger_set", ScriptSettingsSet = "script_settings_set",
        IntegrationActionAllow = "integration_action_allow";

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
        Tool(ScriptsList, "Every team's scripts, or one team's: name, team, what it does, whether it is saved, whether it runs now, and its last run with its outcome.",
            P("team", "string", "Only this team's scripts (its name).", false)),
        Tool(ScriptGet, "One script: its script.json as the app reads it, its settings and limits, its file list, and the text of the files asked for " +
                        "(at most 60000 characters in all). It reads the working files, which differ from the saved version until they are saved.",
            P("team", "string", "The team's name.", true), P("script", "string", "The script's name or key.", true),
            new Param("files", new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Paths of the files whose text is wanted (from the file list)." }, false)),
        Tool(ScriptRuns, "A script's last runs, newest first: status, what started it, whether it was a Test run, when, and the reason of a failed one.",
            P("team", "string", "The team's name.", true), P("script", "string", "The script's name or key.", true),
            P("limit", "integer", "How many (default 10, at most 50).", false)),
        Tool(ScriptRunGet, "One script run: its status, reason, result and the last lines of its output.",
            P("id", "integer", "The run's id (script_runs, script_test_run or script_run).", true)),
        Tool(ScriptCheck, "Check a script's working files as a save does, without saving: a script.json that does not read, a main file that is not there, " +
                          "a JavaScript file that does not parse and an integration the team does not have, each with its file and line.",
            P("team", "string", "The team's name.", true), P("script", "string", "The script's name or key.", true)),
        Tool(ScriptPaused, "A script's breakpoints, and its Debug run when it is paused: where and why (a breakpoint, a step, an uncaught error at the throw), " +
                           "what the run holds meanwhile, the call stack, and the variables of one frame, one level deep. It only reads: the person " +
                           "starts a Debug run and continues, steps and stops it on the Scripts page.",
            P("team", "string", "The team's name.", true), P("script", "string", "The script's name or key.", true),
            P("frame", "integer", "The frame whose variables are wanted, by its number in the call stack (default: the script's own innermost frame).", false),
            P("open", "string", "An object to open one level instead: the text script_paused gave beside it.", false)),
        Tool(ScriptWrite, "Write or delete working files of a script. Nothing runs working files except a Test run or the person's own Run; triggers, tells " +
                          "and agents run the saved version, which this does not change. Paths are inside the script (lib/x.js).",
            P("team", "string", "The team's name.", true), P("script", "string", "The script's name or key.", true),
            new Param("files", new JsonObject { ["type"] = "object", ["additionalProperties"] = new JsonObject { ["type"] = "string" }, ["description"] = "Files to write: each path with its whole new text." }, false),
            new Param("delete", new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Paths of files or folders to delete." }, false)),
        Tool(ScriptTestRun, "Test-run a script's working files and get the outcome, result and last output lines. Tells, host tasks and changing integration " +
                            "calls are simulated; what the script itself writes to files is written for real. It waits a few minutes for the run to end; " +
                            "a run still going then is read with script_run_get.",
            P("team", "string", "The team's name.", true), P("script", "string", "The script's name or key.", true),
            PAny("input", "A sample of what starts the run, as the script's trigger: an object with kind (folder, event, tell, agent, every, cron, once or person) and that kind's fields. Default { kind: person }."),
            P("settings", "object", "Setting values for this run only, by name.", false),
            P("tell_replies", "object", "Made-up replies for the tells the script sends, by member name.", false)),
        Tool(ScriptCreate, "Create a script on a team: a new script member of that team with unsaved working files (a starter main.js and script.json, " +
                           "or the files given). Nothing runs it until it is saved. " + YesNote,
            P("team", "string", "The team's name.", true), P("name", "string", "The script's name (at most 80 characters, free in the team).", true),
            P("description", "string", "What it does, in a sentence.", false),
            new Param("files", new JsonObject { ["type"] = "object", ["additionalProperties"] = new JsonObject { ["type"] = "string" }, ["description"] = "Its files: each path with its text (main.js, script.json, lib/x.js)." }, false),
            Confirm()),
        Tool(ScriptSave, "Check a script's working files and save them as its saved version: from then on its triggers, tells to it and the team's agents run " +
                         "these files. Files that fail the check are not saved, and the problems are returned. " + YesNote,
            P("team", "string", "The team's name.", true), P("script", "string", "The script's name or key.", true), Confirm()),
        Tool(ScriptRun, "Run a script's saved version live: it really tells agents and calls integrations. It waits a few minutes for the run to end; a run " +
                        "still going then is read with script_run_get. Test-run first. " + YesNote,
            P("team", "string", "The team's name.", true), P("script", "string", "The script's name or key.", true),
            PAny("input", "What the run is given (the script reads it as trigger.input), optional."), Confirm()),
        Tool(ScriptTriggerSet, "Give a script a trigger, or change one of its triggers (with id): each fire runs the script's saved version with the fire's " +
                               "details as its trigger. Turning a trigger on (a new enabled trigger, an off one turned on, or an enabled one whose schedule " +
                               "changes) needs the person's yes (the first call shows when it fires and what runs, and returns a token). Turning one off, " +
                               "or saving it with enabled false, needs none.",
            P("team", "string", "The team's name.", true), P("script", "string", "The script's name or key.", true),
            P("name", "string", "The trigger's name.", true), new Param("schedule", ScriptTriggerSchedules.Schema(), true),
            P("enabled", "boolean", "Default true: the trigger fires. false saves it off.", false),
            P("id", "integer", "Change this trigger (one of this script's); without it a new trigger is made.", false), Confirm()),
        Tool(ScriptSettingsSet, "Set a script's setting values (the settings its script.json declares), its timeout and the most tells one run may send. " +
                                "Only what is given changes. " + YesNote,
            P("team", "string", "The team's name.", true), P("script", "string", "The script's name or key.", true),
            P("values", "object", "The setting values, by name (they replace the stored values).", false),
            P("timeout_min", "integer", "The longest a run may take, in minutes (1 to 43200); 0 for no timeout.", false),
            P("max_tells", "integer", "The most tells one run may send (0 to 1000).", false), Confirm()),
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
                    var plan = $"Create the script \"{c.Name}\" on team {c.Team.Name}: a new script member of that team, with unsaved working files ({files}).\n" +
                               (c.Description.Length > 0 ? $"What it does: {c.Description}\n" : "") +
                               "Nothing runs it until it is saved; it is on the Scripts page to read and change.";
                    return new ScriptToolYes(plan, string.Join('\n', name, c.Team.Id, c.Name.ToLowerInvariant(), c.Description, Fingerprint(c.Files.Select(f => (f.Path, f.Text)))));
                }
                case ScriptSave:
                {
                    var (team, script) = await ScriptAsync(args, ct);
                    if (Problems(script).Count > 0 || !await Services.Folders.HasUnsavedAsync(script.TeamId, script.Key, ct)) return null;
                    var files = Services.Folders.Files(script.TeamId, script.Key).Where(f => !f.Folder).ToList();
                    var manifest = ManifestOf(script);
                    var plan = $"Save the working files of the script \"{script.Name}\" of team {team.Name} as its saved version: from then on its triggers, " +
                               $"tells to it and {team.Name}'s agents run exactly these files, unattended.\n" +
                               $"Files: {string.Join(", ", files.Take(40).Select(f => $"{f.Path} ({f.Size} bytes)"))}{(files.Count > 40 ? $" and {files.Count - 40} more" : "")}\n" +
                               $"Integrations it calls: {(manifest is { Integrations.Count: > 0 } ? string.Join(", ", manifest.Integrations) : "none")}\n" +
                               (script.SavedCommit is null ? "It has no saved version yet: this is its first." : $"It replaces the saved version {Short(script.SavedCommit)}.") +
                               " The files are on the Scripts page to read first.";
                    return new ScriptToolYes(plan, string.Join('\n', name, script.Id, script.SavedCommit, WorkingFingerprint(script)));
                }
                case ScriptRun:
                {
                    var (team, script) = await ScriptAsync(args, ct);
                    if (script.SavedCommit is null)
                        throw new ArgumentException($"refused: {script.Name} has no saved version yet, so there is nothing to run live. Test-run it with script_test_run, then save it with script_save. Nothing was run.");
                    if (Services.Runner.IsRunning(script.Id))
                        throw new ArgumentException($"refused: {script.Name} is running now; one run of a script goes at a time. Read it with script_runs. Nothing was started.");
                    var input = args["input"]?.ToJsonString(Plain) ?? "none";
                    var plan = $"Run the script \"{script.Name}\" of team {team.Name} now, LIVE: its saved version {Short(script.SavedCommit)} really tells agents and " +
                               $"calls {team.Name}'s integrations (not a Test run).\nInput: {input}";
                    return new ScriptToolYes(plan, string.Join('\n', name, script.Id, script.SavedCommit, input));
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
                    if (s.Values is not null) lines.Add($"Setting values: {s.Values.ToJsonString(Plain)} (now {Services.Store.Settings(s.Script.MemberId).ToJsonString(Plain)})");
                    if (s.SetTimeout) lines.Add($"Timeout: {TimeoutText(s.TimeoutMin)} (now {TimeoutText(s.Script.TimeoutMin)})");
                    if (s.MaxTells is { } tells) lines.Add($"Most tells per run: {tells} (now {s.Script.MaxTells})");
                    var plan = $"Change the settings of the script \"{s.Script.Name}\" of team {s.Team.Name}; its next runs use them.\n" + string.Join('\n', lines);
                    return new ScriptToolYes(plan, string.Join('\n', name, s.Script.Id, s.Values?.ToJsonString(), s.SetTimeout, s.TimeoutMin, s.MaxTells));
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
        var all = Services.Store.List(team?.Id);
        if (all.Count == 0) return team is null ? "There are no scripts yet." : $"{team.Name} has no scripts.";
        var sb = new StringBuilder();
        foreach (var s in all)
        {
            var last = Services.Store.Runs(s.Id, 1).FirstOrDefault();
            sb.Append("- ").Append(s.Team).Append('/').Append(s.Name).Append(": ").Append(OneLine(s.Description.Length > 0 ? s.Description : "no description")).Append('.');
            sb.Append(s.SavedCommit is null ? " Not saved yet (working files only: nothing runs it but a Test run)." : $" Saved (version {Short(s.SavedCommit)}).");
            if (Services.Runner.IsRunning(s.Id)) sb.Append(" Running now.");
            sb.Append(last is null ? " No runs yet." : string.Create(CultureInfo.InvariantCulture, $" Last run {last.Id}: {last.Status}{(last.Reason is { } r ? " (" + OneLine(r) + ")" : "")}, started {last.StartedAt}."));
            sb.Append('\n');
        }
        return sb.ToString().TrimEnd();
    }

    private async Task<string> GetAsync(JsonObject args, CancellationToken ct)
    {
        var (team, script) = await ScriptAsync(args, ct);
        var folders = Services.Folders;
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"{team.Name}/{script.Name} (key {script.Key}, member {script.Member}): {(script.Description.Length > 0 ? script.Description : "no description")}\n");
        var unsaved = await folders.HasUnsavedAsync(script.TeamId, script.Key, ct);
        sb.Append(script.SavedCommit is null ? "saved: no (working files only)\n"
            : $"saved: yes, version {Short(script.SavedCommit)}; the working files {(unsaved ? "differ from it (unsaved changes)" : "are the same")}\n");
        sb.Append(CultureInfo.InvariantCulture, $"running: {(Services.Runner.IsRunning(script.Id) ? "yes" : "no")}\n");
        sb.Append(CultureInfo.InvariantCulture, $"timeout: {TimeoutText(script.TimeoutMin)}; most tells per run: {script.MaxTells}\n");
        sb.Append("setting values: ").Append(Services.Store.Settings(script.MemberId).ToJsonString(Plain)).Append('\n');
        try
        {
            var manifest = ScriptManifest.Parse(folders.Read(script.TeamId, script.Key, ScriptManifest.File));
            sb.Append("script.json as read: ").Append(JsonNode.Parse(manifest.ToJson())!.ToJsonString(Plain)).Append('\n');
        }
        catch (ScriptProblem e) { sb.Append("script.json does not read: ").Append(e.Message).Append('\n'); }
        var files = folders.Files(script.TeamId, script.Key);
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
            try { text = folders.Read(script.TeamId, script.Key, path); }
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
        var (team, script) = await ScriptAsync(args, ct);
        var runs = Services.Store.Runs(script.Id, (int)Math.Clamp(Long(args, "limit") ?? 10, 1, 50));
        if (runs.Count == 0) return $"{team.Name}/{script.Name} has no runs yet.";
        return string.Join('\n', runs.Select(r => string.Create(CultureInfo.InvariantCulture,
            $"- run {r.Id}: {r.Status} ({(r.Test ? "a Test run of the working files" : r.Working ? "the working files" : "the saved version " + Short(r.Commit))}), " +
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
        var (_, script) = await ScriptAsync(args, ct);
        var breakpoints = ScriptDebugText.Breakpoints(Services.Store.Breakpoints(script.Id));
        if (Services.Runner.DebugOfScript(script.Id) is not { } session)
            return $"{script.Name} has no Debug run going{(Services.Runner.IsRunning(script.Id) ? " (the run that goes now is not a Debug run)" : "")}. " +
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
        var (_, script) = await ScriptAsync(args, ct);
        var problems = Problems(script);
        return problems.Count == 0 ? $"ok: {script.Name}'s working files have no problems; they can be saved." : ProblemsText(script, problems);
    }

    private IReadOnlyList<ScriptProblem> Problems(ScriptRow script) =>
        ScriptChecks.Check(Services.Folders.FolderOf(script.TeamId, script.Key), script.Team, name => Services.TeamHasIntegration(script.Team, name));

    private static string ProblemsText(ScriptRow script, IReadOnlyList<ScriptProblem> problems) =>
        $"{script.Name}'s working files have {problems.Count} problem(s); they cannot be saved until each is fixed:\n" +
        string.Join('\n', problems.Select(p => $"- {p.File ?? "(the script)"}{(p.Line is { } line ? ":" + line.ToString(CultureInfo.InvariantCulture) : "")}: {p.Message}"));

    // ------------------------------------------------------------------ working files and runs

    private async Task<string> WriteAsync(JsonObject args, CancellationToken ct)
    {
        var (team, script) = await ScriptAsync(args, ct);
        var files = Files(args, "files");
        var delete = Strings(args, "delete");
        if (files.Count == 0 && delete.Count == 0) throw new ArgumentException("give 'files' (each path with its text) or 'delete' (paths)");
        if (Services.CodeConciergeWorking(script.Id))
            throw new ArgumentException($"refused: the code concierge is working on {team.Name}/{script.Name}, and its working files are that turn's until it ends. " +
                                        "Wait for the turn to end, or ask the person to stop it in the script's Code concierge pane, then call script_write again. Nothing was changed.");
        var folders = Services.Folders;
        var done = new List<string>();
        try
        {
            foreach (var (path, text) in files)
            {
                folders.Write(script.TeamId, script.Key, path, text);
                done.Add("wrote " + path);
            }
            foreach (var path in delete)
            {
                folders.DeleteFile(script.TeamId, script.Key, path);
                done.Add("deleted " + path);
            }
        }
        catch (ScriptProblem e)
        {
            throw new ArgumentException($"refused: {e.Message}. {(done.Count == 0 ? "Nothing was changed." : "Done before it: " + string.Join(", ", done) + ".")}");
        }
        return $"ok: {string.Join(", ", done)} in the working files of {team.Name}/{script.Name}. " +
               (script.SavedCommit is null ? "It is not saved yet: nothing runs it but a Test run." : "Its saved version is unchanged: triggers, tells and agents run that one until the person says yes to a save.");
    }

    private async Task<string> TestRunAsync(JsonObject args, CancellationToken ct)
    {
        var (_, script) = await ScriptAsync(args, ct);
        var input = args["input"] is { } given ? Node(given, "input") : new JsonObject { ["kind"] = "person" };
        // Who started it is kept, so the run's list says so: the Concierge, or the paired program by its name.
        var by = Provenance.Actor.Current?.Client is { } program ? "test:program:" + program : "test:concierge";
        var start = Services.Runner.Start(script.Id, by, input, new ScriptRunOptions(Test: true, Working: true, Settings: Obj(args, "settings"), TellReplies: Obj(args, "tell_replies")));
        return await StartedAsync(script, start, ct);
    }

    private async Task<string> RunAsync(JsonObject args, CancellationToken ct)
    {
        var (_, script) = await ScriptAsync(args, ct);
        var who = Provenance.Actor.Current;
        var trigger = new JsonObject { ["kind"] = "person", ["input"] = args["input"] is { } given ? Node(given, "input") : null };
        var start = Services.Runner.Start(script.Id, who?.Client is { } program ? "program:" + program : "concierge", trigger);
        return "ok: started a live run. " + await StartedAsync(script, start, ct);
    }

    /// <summary>Waits for a run just started (up to <see cref="ScriptServices.RunWait"/>) and gives its outcome; a run that did not start is refused with why.</summary>
    private async Task<string> StartedAsync(ScriptRow script, ScriptStart start, CancellationToken ct)
    {
        if (!start.Started || start.RunId is not { } runId)
            throw new ArgumentException(start.Reason == ScriptRunner.AlreadyRunning
                ? $"refused: {script.Name} is running now; one run of a script goes at a time. Read it with script_runs. Nothing was started."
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

    private sealed record CreatePlan(TeamSummary Team, string Name, string Description, IReadOnlyList<(string Path, string Text)> Files);

    private async Task<CreatePlan> CreatePlanAsync(JsonObject args, CancellationToken ct)
    {
        var team = await TeamAsync(Required(args, "team"), ct);
        var name = Required(args, "name").Trim();
        if (name.Length > 80) throw new ArgumentException("refused: a script needs a name of at most 80 characters. Nothing was made.");
        if (Services.Store.List(team.Id).Any(s => Same(s.Name, name)))
            throw new ArgumentException($"refused: {team.Name} already has a script named {name}. Change it with script_write, or pick another name. Nothing was made.");
        if ((await bus.AgentCardsAsync(team.Id, ct)).Any(c => Same(c.Member.Name, name)))
            throw new ArgumentException($"refused: {team.Name} already has a member named {name}, and a script is a member of its team: pick another name. Nothing was made.");
        return new CreatePlan(team, name, (Optional(args, "description") ?? "").Trim(), Files(args, "files"));
    }

    private async Task<string> CreateAsync(JsonObject args, CancellationToken ct)
    {
        var c = await CreatePlanAsync(args, ct);
        var made = await ui("scripts.create", new JsonObject { ["teamId"] = c.Team.Id, ["name"] = c.Name, ["description"] = c.Description }, ct) as JsonObject
                   ?? throw new ArgumentException("refused: the script was not made");
        var script = Services.Store.Get(made["id"]!.GetValue<long>())!;
        var skipped = new List<string>();
        foreach (var (path, text) in c.Files)
        {
            try { Services.Folders.Write(script.TeamId, script.Key, path, text); }
            catch (ScriptProblem e) { skipped.Add($"{path}: {e.Message}"); }
        }
        var files = Services.Folders.Files(script.TeamId, script.Key).Where(f => !f.Folder).Select(f => f.Path);
        return $"ok: created the script \"{script.Name}\" on team {c.Team.Name} with unsaved working files ({string.Join(", ", files)})." +
               (skipped.Count > 0 ? $" Not written: {string.Join("; ", skipped)}." : "") +
               " Nothing runs it until it is saved. Tell the person it is on the Scripts page. Next: script_check, script_test_run, then script_save.";
    }

    private async Task<string> SaveAsync(JsonObject args, CancellationToken ct)
    {
        var (team, script) = await ScriptAsync(args, ct);
        var problems = Problems(script);
        if (problems.Count > 0) return "not saved. " + ProblemsText(script, problems);
        if (!await Services.Folders.HasUnsavedAsync(script.TeamId, script.Key, ct))
            return $"nothing to save: the working files of {team.Name}/{script.Name} are its saved version {Short(script.SavedCommit)} already.";
        var saved = await ui("scripts.save", new JsonObject { ["id"] = script.Id }, ct) as JsonObject ?? [];
        if (saved["saved"] is not JsonValue v || !v.TryGetValue<bool>(out var ok) || !ok)
            return "not saved: " + (saved["problems"]?.ToJsonString(Plain) ?? "the save was refused");
        return $"ok: saved {team.Name}/{script.Name} as version {Short(saved["commit"]?.GetValue<string>())}: its triggers, tells to it and {team.Name}'s agents run this version.";
    }

    private sealed record SettingsPlan(TeamSummary Team, ScriptRow Script, JsonObject? Values, bool SetTimeout, int? TimeoutMin, int? MaxTells);

    private async Task<SettingsPlan> SettingsPlanAsync(JsonObject args, CancellationToken ct)
    {
        var (team, script) = await ScriptAsync(args, ct);
        var values = Obj(args, "values");
        var timeout = Long(args, "timeout_min");
        var tells = Long(args, "max_tells");
        if (values is null && timeout is null && tells is null) throw new ArgumentException("give 'values', 'timeout_min' or 'max_tells'");
        return new SettingsPlan(team, script, values, timeout is not null, timeout is null or 0 ? null : checked((int)timeout.Value), tells is { } n ? checked((int)n) : null);
    }

    private async Task<string> SettingsSetAsync(JsonObject args, CancellationToken ct)
    {
        var s = await SettingsPlanAsync(args, ct);
        var p = new JsonObject { ["id"] = s.Script.Id };
        if (s.Values is not null) p["values"] = s.Values.DeepClone();
        if (s.SetTimeout) p["timeoutMin"] = s.TimeoutMin;
        if (s.MaxTells is { } tells) p["maxTells"] = tells;
        await ui("scripts.settings", p, ct);
        var now = Services.Store.Get(s.Script.Id)!;
        return $"ok: {s.Team.Name}/{now.Name}: setting values {Services.Store.Settings(now.MemberId).ToJsonString(Plain)}; timeout {TimeoutText(now.TimeoutMin)}; most tells per run {now.MaxTells}.";
    }

    // ------------------------------------------------------------------ a script's trigger

    /// <summary>
    /// What a script_trigger_set call would save: the triggers.save parameters, the draft they read as, the trigger it changes
    /// (with id), whether it needs the person's yes, the plan and the key the yes is bound to. Refuses (nothing saved) an
    /// unknown script and an id that is not one of this script's triggers.
    /// </summary>
    private sealed record TriggerPlan(TeamSummary Team, ScriptRow Script, JsonObject Save, TriggerDraft Draft, TriggerRow? Existing, bool NeedsYes, string When, string Plan, string Key);

    private async Task<TriggerPlan> TriggerPlanAsync(JsonObject args, CancellationToken ct)
    {
        var (team, script) = await ScriptAsync(args, ct);
        var id = Long(args, "id");
        TriggerRow? existing = null;
        if (id is { } tid)
        {
            existing = (await bus.TriggersAsync(team.Id, ct)).FirstOrDefault(t => t.Id == tid);
            if (existing is null || existing.MemberId != script.MemberId)
                throw new ArgumentException($"refused: trigger {tid} is not one of {team.Name}/{script.Name}'s triggers. Nothing was saved.");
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
        var plan = $"Turn on the trigger \"{draft.Name.Trim()}\" of the script \"{script.Name}\" of team {team.Name} ({what}): it fires {when}.\n{runs}";
        var bound = string.Join('\n', ScriptTriggerSet, team.Id, script.MemberId, draft.Name.Trim().ToLowerInvariant(), scheduleKey, draft.Enabled, id, script.SavedCommit);
        return new TriggerPlan(team, script, save, draft, existing, needsYes, when, plan, bound);
    }

    private async Task<string> TriggerSetAsync(JsonObject args, CancellationToken ct)
    {
        var t = await TriggerPlanAsync(args, ct);
        var saved = await ui("triggers.save", t.Save, ct) as JsonObject;
        var id = saved?["id"]?.ToString() ?? t.Existing?.Id.ToString(CultureInfo.InvariantCulture) ?? "?";
        return t.Draft.Enabled
            ? $"ok: saved trigger {id} \"{t.Draft.Name.Trim()}\" of the script {t.Team.Name}/{t.Script.Name}: on, it fires {t.When}."
            : $"ok: saved trigger {id} \"{t.Draft.Name.Trim()}\" of the script {t.Team.Name}/{t.Script.Name}: off, it does not fire until it is turned on.";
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

    /// <summary>The team and the script a call names (the script by its name, else its key).</summary>
    private async Task<(TeamSummary Team, ScriptRow Script)> ScriptAsync(JsonObject args, CancellationToken ct)
    {
        var team = await TeamAsync(Required(args, "team"), ct);
        var name = Required(args, "script");
        var all = Services.Store.List(team.Id);
        var script = all.FirstOrDefault(s => Same(s.Name, name)) ?? all.FirstOrDefault(s => Same(s.Key, name))
                     ?? throw new ArgumentException($"{team.Name} has no script named '{name}'. Its scripts: {(all.Count == 0 ? "none" : string.Join(", ", all.Select(s => s.Name)))}.");
        return (team, script);
    }

    private ScriptManifest? ManifestOf(ScriptRow s)
    {
        try { return ScriptManifest.Parse(Services.Folders.Read(s.TeamId, s.Key, ScriptManifest.File)); }
        catch (ScriptProblem) { return null; }
    }

    /// <summary>What a script's working files hold, as one value: any change to a file's path or bytes gives another.</summary>
    private string WorkingFingerprint(ScriptRow s)
    {
        var folder = Services.Folders.FolderOf(s.TeamId, s.Key);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var f in Services.Folders.Files(s.TeamId, s.Key).Where(f => !f.Folder).OrderBy(f => f.Path, StringComparer.Ordinal))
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
        args[name] is JsonValue v ? (Ui.UiRpc.WholeNumber(v, out var i) ? i : v.TryGetValue<string>(out var s) && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var j) ? j : null) : null;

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
