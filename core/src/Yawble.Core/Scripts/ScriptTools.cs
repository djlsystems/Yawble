using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;

namespace Yawble.Core.Scripts;

/// <summary>
/// A team's scripts as its agents use them (the bus tools scripts_list, script_run, script_result, script_propose):
/// every agent of a team may run that team's saved scripts and read the outcome, so known, repeated steps cost one tool
/// call; the Manager may propose a new one, which waits for the person on the Scripts page. No agent creates, changes
/// or saves a script, and no agent reaches another team's.
/// </summary>
public sealed class ScriptTools(ScriptStore store, ScriptFolders folders, ScriptRunner runner, ScriptProposals proposals, TimeProvider? clock = null) : IScriptTools
{
    /// <summary>How long script_run waits for the run it started before it answers "still going".</summary>
    public TimeSpan RunWait { get; init; } = TimeSpan.FromMinutes(10);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>One line per saved script of the member's team, for every run's prompt; none when the team has none.</summary>
    public IReadOnlyList<string> PromptLines(MemberRef member)
    {
        var saved = store.List(member.TeamId).Where(s => s.SavedCommit is not null).ToList();
        if (saved.Count == 0) return [];
        var lines = new List<string>
        {
            "Your team has scripts for steps it repeats. When a step you are about to do by hand is one of these, run the script with script_run instead " +
            "(scripts_list says what input each takes):",
        };
        lines.AddRange(saved.Select(s => $"- {s.Name}: {OneLine(s.Description.Length > 0 ? s.Description : "no description")}"));
        return lines;
    }

    public string List(MemberRef caller)
    {
        var all = store.List(caller.TeamId);
        var sb = new StringBuilder();
        if (all.Count == 0) sb.Append($"{caller.Team} has no scripts.");
        foreach (var s in all)
        {
            var last = store.Runs(s.Id, 1).FirstOrDefault();
            sb.Append("- ").Append(s.Name).Append(": ").Append(OneLine(s.Description.Length > 0 ? s.Description : "no description")).Append('.');
            if (s.SavedCommit is null) sb.Append(" Not saved yet: it cannot be run until the person saves it.");
            else if (Manifest(s) is { Input.Length: > 0 } m) sb.Append(" Input: ").Append(OneLine(m.Input)).Append('.');
            if (runner.IsRunning(s.Id)) sb.Append(" Running now.");
            else if (last is not null) sb.Append(CultureInfo.InvariantCulture, $" Last run {last.Id}: {last.Status}{(last.Reason is { } r ? " (" + OneLine(r) + ")" : "")}.");
            sb.Append('\n');
        }
        if (caller.Role == MemberRole.Manager)
        {
            var mine = proposals.OfTeam(caller.TeamId);
            foreach (var p in mine.Where(p => p.State == ScriptProposalState.Open))
                sb.Append(CultureInfo.InvariantCulture, $"Your proposal \"{p.Name}\" waits for the person. Do not propose another until it is answered.\n");
            foreach (var p in mine.Where(p => p.State == ScriptProposalState.Never))
                sb.Append(CultureInfo.InvariantCulture, $"The person said not to suggest \"{p.Name}\" again ({OneLine(p.Does)}). Do not propose it or the same thing under another name.\n");
        }
        return sb.ToString().TrimEnd();
    }

    public async Task<string> RunAsync(RunContext run, string name, JsonNode? input, CancellationToken ct)
    {
        var caller = run.Member;
        var script = Find(caller, name);
        if (script.SavedCommit is null) throw new BusRefusal("not_saved", $"{script.Name} is not saved yet: the person saves it on the Scripts page before it can be run");
        var trigger = new JsonObject { ["kind"] = "agent", ["by"] = caller.Name, ["input"] = input?.DeepClone() };
        var start = runner.Start(script.Id, "agent:" + caller.Name, trigger);
        if (!start.Started || start.RunId is not { } runId)
            throw new BusRefusal("not_started", start.Reason == ScriptRunner.AlreadyRunning
                ? $"{script.Name} is running now. Wait and try again, or read its last run with script_result."
                : $"{script.Name} did not start: {start.Reason}");
        // The agent waits on the script, not on itself: its idle watchdog is held meanwhile.
        run.IdleClock?.Hold();
        try
        {
            var deadline = _clock.GetUtcNow() + RunWait;
            while (store.Run(runId) is { Status: ScriptRunStatus.Running } && _clock.GetUtcNow() < deadline)
                await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
        }
        finally { run.IdleClock?.Resume(); }
        return Outcome(script, store.Run(runId)!, waited: true);
    }

    public string Result(MemberRef caller, long runId)
    {
        var run = store.Run(runId) ?? throw new BusRefusal("no_such_run", $"there is no script run {runId}");
        var script = store.Get(run.ScriptId);
        if (script is null || script.TeamId != caller.TeamId) throw new BusRefusal("no_such_run", $"there is no script run {runId} in {caller.Team}");
        return Outcome(script, run, waited: false);
    }

    public string Propose(MemberRef caller, string name, string does, string replaces, string? trigger, JsonObject? files)
    {
        if (caller.Role != MemberRole.Manager) throw new BusRefusal("not_allowed", "only the Manager proposes a script; tell your Manager what repeats");
        name = name.Trim();
        if (name.Length is 0 or > 80) throw new BusRefusal("invalid", "a proposal needs a name of at most 80 characters");
        if (string.IsNullOrWhiteSpace(does) || does.Length > ScriptProposals.MaxTextChars) throw new BusRefusal("invalid", "say what the script would do, in at most 2000 characters");
        if (string.IsNullOrWhiteSpace(replaces) || replaces.Length > ScriptProposals.MaxTextChars)
            throw new BusRefusal("invalid", "say which repeated work it replaces (the deliverables, the steps), in at most 2000 characters");
        if (store.List(caller.TeamId).Any(s => Same(s.Name, name) || Same(s.Key, ScriptFolders.KeyFrom(name))))
            throw new BusRefusal("exists", $"{caller.Team} already has a script named {name}; run it with script_run, or tell the person what it lacks");
        var earlier = proposals.OfTeam(caller.TeamId);
        if (earlier.FirstOrDefault(p => p.State == ScriptProposalState.Open) is { } open)
            throw new BusRefusal("waiting", $"your proposal \"{open.Name}\" still waits for the person; one at a time");
        if (earlier.Any(p => p.State == ScriptProposalState.Never && Same(p.Name, name)))
            throw new BusRefusal("declined", $"the person said not to suggest \"{name}\" again");
        if (earlier.Any(p => Same(p.Name, name)))
            throw new BusRefusal("proposed", $"\"{name}\" was proposed before; the person has it on the Scripts page");
        JsonObject? draft = null;
        if (files is { Count: > 0 })
        {
            if (files.Count > ScriptProposals.MaxFiles) throw new BusRefusal("invalid", $"a draft holds at most {ScriptProposals.MaxFiles} files");
            draft = [];
            foreach (var (path, text) in files)
            {
                if (text is not JsonValue v || !v.TryGetValue<string>(out var content)) throw new BusRefusal("invalid", $"the draft file {path} needs its text");
                if (content.Length > ScriptProposals.MaxFileChars) throw new BusRefusal("invalid", $"the draft file {path} is too long");
                draft[path] = content;
            }
        }
        var made = proposals.Add(caller.TeamId, name, does.Trim(), replaces.Trim(), string.IsNullOrWhiteSpace(trigger) ? null : trigger.Trim(), draft, caller.Name);
        Proposed?.Invoke(made);
        return $"proposed: \"{name}\" waits for the person on the Scripts page (proposal {made.Id}). Nothing runs until the person makes and saves it. Carry on with the work as it is done today.";
    }

    /// <summary>Raised when a Manager proposed a script (the window is told).</summary>
    public event Action<ScriptProposal>? Proposed;

    /// <summary>
    /// The person's "Create it": a new script of the proposal's team, with the Manager's draft files (when they are
    /// usable paths) as unsaved working files. The caller made the member and passes the new script's row.
    /// </summary>
    public IReadOnlyList<string> WriteDraft(ScriptProposal proposal, ScriptRow script)
    {
        var skipped = new List<string>();
        foreach (var (path, text) in proposal.Files ?? [])
        {
            try { folders.Write(script.TeamId, script.Key, path, text!.GetValue<string>()); }
            catch (ScriptProblem e) { skipped.Add($"{path}: {e.Message}"); }
        }
        return skipped;
    }

    private ScriptRow Find(MemberRef caller, string name)
    {
        var all = store.List(caller.TeamId);
        return all.FirstOrDefault(s => Same(s.Name, name)) ?? all.FirstOrDefault(s => Same(s.Key, name))
            ?? throw new BusRefusal("no_such_script", $"{caller.Team} has no script named '{name}'. Its scripts: {(all.Count == 0 ? "none" : string.Join(", ", all.Select(s => s.Name)))}.");
    }

    private ScriptManifest? Manifest(ScriptRow s)
    {
        try { return ScriptManifest.Parse(folders.Read(s.TeamId, s.Key, ScriptManifest.File)); }
        catch (ScriptProblem) { return null; }
    }

    private static string Outcome(ScriptRow script, ScriptRunRow run, bool waited)
    {
        var sb = new StringBuilder();
        if (run.Status == ScriptRunStatus.Running)
            sb.Append(CultureInfo.InvariantCulture, $"{script.Name}: run {run.Id} is still going{(waited ? " after the wait" : "")}. Read it later with script_result (run {run.Id}); do not start it again.");
        else
            sb.Append(CultureInfo.InvariantCulture, $"{script.Name}: run {run.Id} {run.Status}{(run.Reason is { } r ? ": " + r : "")}.");
        if (run.Result is { } result) sb.Append("\nResult: ").Append(result.ToJsonString(Plain));
        var tail = Tail(run.Log, 40, 6000);
        if (tail.Length > 0) sb.Append("\nLast lines of its output:\n").Append(tail);
        return sb.ToString();
    }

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
}
