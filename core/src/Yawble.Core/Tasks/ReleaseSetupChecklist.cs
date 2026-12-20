using System.Globalization;
using Yawble.Core.Teams;

namespace Yawble.Core.Tasks;

/// <summary>
/// One line of a release computer's setup check, as scripts/release-platform.mjs --check-setup writes it:
/// <c>ok    &lt;what&gt;: &lt;said&gt;</c> (State "ok") or <c>FAIL  &lt;what&gt;: &lt;message&gt;</c> (State "fail"). Any other
/// line is kept as it was written (State "other", <see cref="What"/> empty): it is shown, never dropped.
/// </summary>
/// <param name="Text">What it said (ok), the message as written (fail), or the whole line (other).</param>
/// <param name="Action">The one action the line offers, or null: <see cref="ReleaseSetupChecklist.UpdateCheckoutAction"/>.</param>
public sealed record ReleaseCheckLine(string State, string What, string Text, string? Action = null)
{
    public const string Ok = "ok", Fail = "fail", Other = "other";
}

/// <summary>
/// A team's release setup checklist for one platform: the entry in Needs you.
/// </summary>
/// <param name="State">ok (every line ok: the entry is closed), failing, waiting (the check waits for the person's
/// approval of its host task), checking (a check is under way), or not-run (the check could not run; the line says why).</param>
/// <param name="Source">"check" (the check task ran or was asked for) or "watcher" (a release watcher run failed for a setup reason).</param>
/// <param name="Result">The check's own summary (its "RESULT: ..." line), or null.</param>
public sealed record ReleaseChecklistResult(long TeamId, string Team, string Platform, string State, IReadOnlyList<ReleaseCheckLine> Lines,
    string Source, string? Result, long? RunId, int? ExitCode, long? AskId, string At)
{
    public const string Ok = "ok", Failing = "failing", Waiting = "waiting", Checking = "checking", NotRun = "not-run";

    /// <summary>Whether the entry waits in Needs you: anything but every line ok.</summary>
    public bool Open => State != Ok;

    /// <summary>The host task the check runs: release-&lt;platform&gt;-check.</summary>
    public string Task => ReleaseSetupChecklist.TaskName(Platform);
}

/// <summary>What happened when the check's host task was asked for (<see cref="IReleaseCheckHost.RunAsync"/>).</summary>
/// <param name="Kind">ran (it ran to its end: exit code and output), asked (it waits for the person's approval), or refused (nothing ran: Text says why).</param>
public sealed record ReleaseCheckRun(string Kind, string Text, long? RunId = null, int? ExitCode = null, string Output = "", long? AskId = null)
{
    public const string Ran = "ran", Asked = "asked", Refused = "refused";
}

/// <summary>What the checklist needs of the app: the team, its host tasks and its checkout. <see cref="HostTaskReleaseCheckHost"/> in the app; tests fake it.</summary>
public interface IReleaseCheckHost
{
    /// <summary>A team by its id (as text) or its name; null when there is none.</summary>
    Task<long?> TeamIdAsync(string team, CancellationToken ct);

    string? TeamName(long teamId);

    /// <summary>
    /// Asks for one run of the team's host task as <paramref name="requester"/>, with the usual approval rules: a standing
    /// approval runs it (and this waits for its end), otherwise the person is asked. Never answers an ask itself.
    /// </summary>
    Task<ReleaseCheckRun> RunAsync(long teamId, string task, string requester, string reason, CancellationToken ct);

    /// <summary>Whether the task's checkout is behind origin's base branch and scripts/release-platform.mjs differs there (as of the last fetch).</summary>
    Task<bool> ScriptChangedAsync(long teamId, string task, CancellationToken ct);

    /// <summary>git_checkout_update on the task's checkout: a fast-forward only. Throws <see cref="ArgumentException"/> when it was refused.</summary>
    Task<string> UpdateCheckoutAsync(long teamId, string task, CancellationToken ct);

    /// <summary>The output of a run a wake-up is about (its log's tail, already masked).</summary>
    string OutputOf(TaskWake wake);
}

/// <summary>
/// The release setup checklist in Needs you: one entry per team and platform (mac, linux), updated in place.
/// <list type="bullet">
/// <item><see cref="RunCheckAsync"/> runs the team's host task release-&lt;platform&gt;-check once, through the host tasks
/// (the person's approval as for any program), reads its lines (<see cref="Parse"/>) and posts the entry. Every line ok closes it.</item>
/// <item>A release watcher run that fails for a setup reason (its task exits 7, or a FAIL line) posts the same entry (<see cref="OnWatcherRunAsync"/>).</item>
/// <item>When the checkout is behind origin and the release script changed there, the entry has the line
/// <see cref="ScriptChangedLine"/>, whose one action brings the checkout up to date (<see cref="UpdateCheckoutAsync"/>);
/// the check then runs again and its approval is asked as usual.</item>
/// </list>
/// It never answers a prompt of the system, never runs sudo and never makes a secret: it runs the check task, reads what
/// it said, and shows a FAIL message as written for the person to act on.
/// </summary>
public sealed class ReleaseSetupChecklist(IReleaseCheckHost host, TimeProvider? clock = null)
{
    public static readonly IReadOnlyList<string> Platforms = ["mac", "linux"];

    /// <summary>The exit code of the release script when this computer's setup has a problem.</summary>
    public const int SetupExitCode = 7;

    /// <summary>The script whose change needs the checkout updated and the task approved again.</summary>
    public const string ReleaseScript = "scripts/release-platform.mjs";

    /// <summary>The name of the script that watches for releases (scripts/release-watcher).</summary>
    public const string WatcherScript = "release-watcher";

    public const string ScriptChangedWhat = "the release script changed";
    public const string ScriptChangedLine = ScriptChangedWhat + ": update the checkout and approve it again";
    public const string UpdateCheckoutAction = "updateCheckout";

    public static string TaskName(string platform) => $"release-{platform}-check";

    /// <summary>Who asks for the check task: "&lt;team&gt;/release-setup-check". Its wake-ups come back here (<see cref="IsRequester"/>), never to an agent.</summary>
    public static string Requester(string team) => $"{team}/{RequesterName}";

    public const string RequesterName = "release-setup-check";

    public static bool IsRequester(string member) =>
        member.EndsWith("/" + RequesterName, StringComparison.OrdinalIgnoreCase);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly Dictionary<(long, string), ReleaseChecklistResult> _entries = [];
    private readonly Dictionary<(long, string), Task<ReleaseChecklistResult>> _checking = [];

    /// <summary>Called after an entry changed (Needs you reads again).</summary>
    public Action? Changed { get; set; }

    // ------------------------------------------------------------------ what Needs you reads

    /// <summary>The entries waiting for the person (every one with <paramref name="all"/>), newest first.</summary>
    public IReadOnlyList<ReleaseChecklistResult> Entries(long? teamId = null, bool all = false)
    {
        lock (_gate)
            return [.. _entries.Values.Where(e => (all || e.Open) && (teamId is null || e.TeamId == teamId)).OrderByDescending(e => e.At, StringComparer.Ordinal)];
    }

    public int OpenCount() { lock (_gate) return _entries.Values.Count(e => e.Open); }

    public ReleaseChecklistResult? Entry(long teamId, string platform)
    {
        lock (_gate) return _entries.GetValueOrDefault((teamId, platform));
    }

    // ------------------------------------------------------------------ the check

    /// <summary>
    /// Runs the team's host task release-&lt;platform&gt;-check once and posts what it said as the team's checklist for
    /// that platform (updated in place). Waits for the run when a standing approval starts it; when the person is asked
    /// first, the entry says so and is updated when the run ends. <paramref name="teamId"/> is the team's id or its name.
    /// </summary>
    public async Task<ReleaseChecklistResult> RunCheckAsync(string teamId, string platform, CancellationToken ct)
    {
        var p = PlatformOf(platform);
        var id = await host.TeamIdAsync(teamId?.Trim() ?? "", ct) ?? throw new ArgumentException($"there is no team '{teamId}'");
        var team = host.TeamName(id) ?? throw new ArgumentException($"there is no team '{teamId}'");
        Task<ReleaseChecklistResult> run;
        lock (_gate)
        {
            if (_checking.TryGetValue((id, p), out var under)) run = under;
            else
            {
                run = CheckLockedOutAsync(id, team, p, ct);
                _checking[(id, p)] = run;
            }
        }
        return await run;
    }

    /// <summary>"Check again": starts the check and answers at once with the entry as checking; the result arrives as the entry's change.</summary>
    public ReleaseChecklistResult CheckAgain(long teamId, string platform)
    {
        var p = PlatformOf(platform);
        var team = host.TeamName(teamId) ?? throw new ArgumentException($"there is no team {teamId}");
        _ = RunCheckAsync(teamId.ToString(CultureInfo.InvariantCulture), p, CancellationToken.None)
            .ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        return Entry(teamId, p) ?? Post(teamId, team, p, ReleaseChecklistResult.Checking, [], "check", null, null, null, null);
    }

    private async Task<ReleaseChecklistResult> CheckLockedOutAsync(long id, string team, string p, CancellationToken ct)
    {
        await Task.Yield();
        try
        {
            var before = Entry(id, p);
            Post(id, team, p, ReleaseChecklistResult.Checking, before?.Lines ?? [], "check", before?.Result, before?.RunId, before?.ExitCode, before?.AskId);
            var changed = await ScriptChangedSafeAsync(id, TaskName(p), ct);
            ReleaseCheckRun r;
            try
            {
                r = await host.RunAsync(id, TaskName(p), Requester(team), $"check that this computer is set up to build and upload the {p} release files", ct);
            }
            catch (ArgumentException e) { r = new ReleaseCheckRun(ReleaseCheckRun.Refused, e.Message); }
            return Apply(id, team, p, r, changed, "check");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return Post(id, team, p, ReleaseChecklistResult.NotRun, [new ReleaseCheckLine(ReleaseCheckLine.Fail, TaskName(p), $"the check could not run: {e.Message}")],
                "check", null, null, null, null);
        }
        finally
        {
            lock (_gate) _checking.Remove((id, p));
        }
    }

    /// <summary>The entry from what one ask for the check task gave: its lines, a wait for the person, or why nothing ran.</summary>
    private ReleaseChecklistResult Apply(long id, string team, string p, ReleaseCheckRun r, bool scriptChanged, string source)
    {
        var task = TaskName(p);
        var lines = new List<ReleaseCheckLine>();
        if (scriptChanged) lines.Add(ScriptChanged());
        switch (r.Kind)
        {
            case ReleaseCheckRun.Ran:
            {
                var (parsed, result) = ParseWithResult(r.Output);
                // The check's every line is shown; a release run's build output is not a checklist, only its ok and FAIL lines are.
                lines.AddRange(source == "watcher" ? parsed.Where(l => l.State != ReleaseCheckLine.Other) : parsed);
                if (r.ExitCode != 0 && !lines.Any(l => l.State == ReleaseCheckLine.Fail))
                    lines.Add(new ReleaseCheckLine(ReleaseCheckLine.Fail, task, r.ExitCode is { } code ? $"exited {code}{(result is null ? "" : ": " + result)}" : "did not finish"));
                if (r.ExitCode == 0 && !lines.Any(l => l.State == ReleaseCheckLine.Ok) && !lines.Any(l => l.State == ReleaseCheckLine.Fail))
                    lines.Add(new ReleaseCheckLine(ReleaseCheckLine.Fail, task, "it said no ok line: is it the setup check (--check-setup)?"));
                var state = lines.Any(l => l.State == ReleaseCheckLine.Fail) ? ReleaseChecklistResult.Failing : ReleaseChecklistResult.Ok;
                return Post(id, team, p, state, lines, source, result, r.RunId, r.ExitCode, null);
            }
            case ReleaseCheckRun.Asked:
                lines.Add(new ReleaseCheckLine(ReleaseCheckLine.Fail, task, $"waits for your approval in Needs you{(r.AskId is { } ask ? $" (request {ask})" : "")}; the checklist is updated when it has run"));
                return Post(id, team, p, ReleaseChecklistResult.Waiting, lines, source, null, null, null, r.AskId);
            default:
                lines.Add(new ReleaseCheckLine(ReleaseCheckLine.Fail, task, Plain(r.Text)));
                return Post(id, team, p, ReleaseChecklistResult.NotRun, lines, source, null, null, null, null);
        }
    }

    private static ReleaseCheckLine ScriptChanged() =>
        new(ReleaseCheckLine.Fail, ScriptChangedWhat, "update the checkout and approve it again", UpdateCheckoutAction);

    private async Task<bool> ScriptChangedSafeAsync(long id, string task, CancellationToken ct)
    {
        try { return await host.ScriptChangedAsync(id, task, ct); }
        catch (Exception e) when (e is not OperationCanceledException) { return false; }
    }

    /// <summary>
    /// A host task run ended for the checklist's own requester (a run the person approved after being asked, or one a
    /// standing approval started): its entry is updated from it. False when the wake-up is not the checklist's.
    /// </summary>
    public bool OnWake(TaskWake wake)
    {
        if (!IsRequester(wake.Member)) return false;
        if (wake.Progress) return true; // queued, or a queued run started: its result comes later
        var team = host.TeamName(wake.TeamId) ?? wake.Member[..wake.Member.LastIndexOf('/')];
        // A run names its task; an ask that ended with nothing run (declined, gone stale) is the team's entry that waits.
        var p = wake.Run is { } run
            ? PlatformOfTask(run.TaskName)
            : Platforms.FirstOrDefault(x => Entry(wake.TeamId, x)?.State == ReleaseChecklistResult.Waiting);
        if (p is null) return true;
        var before = Entry(wake.TeamId, p);
        ReleaseCheckRun r = wake.Run is { } ran
            ? ran.State == "refused" || ran.ExitCode is null && !ran.TimedOut && ran.KilledBy is null
                ? new ReleaseCheckRun(ReleaseCheckRun.Refused, $"{ran.TaskName} did not run (run {ran.Id}): {FirstLine(wake.Text)}", ran.Id)
                : new ReleaseCheckRun(ReleaseCheckRun.Ran, wake.Text, ran.Id, ran.TimedOut || ran.KilledBy is not null ? null : ran.ExitCode, host.OutputOf(wake))
            : new ReleaseCheckRun(ReleaseCheckRun.Refused, wake.Declined ? $"you declined it: {FirstLine(wake.Text)}" : FirstLine(wake.Text));
        var changed = before?.Lines.Any(l => l.Action == UpdateCheckoutAction) == true;
        Apply(wake.TeamId, team, p, r, changed, before?.Source ?? "check");
        return true;
    }

    // ------------------------------------------------------------------ the release watcher

    /// <summary>
    /// A run of the release watcher's host task ended (the wake-up of a script's member). When it failed for a setup
    /// reason (it exited <see cref="SetupExitCode"/>, or said a FAIL line) the team's checklist for its platform is posted
    /// from what it said. Returns the entry, or null when the run was not a setup failure.
    /// </summary>
    public async Task<ReleaseChecklistResult?> OnWatcherRunAsync(TaskWake wake, HostTaskDef? def, CancellationToken ct = default)
    {
        if (wake.Run is not { } run) return null;
        var output = host.OutputOf(wake);
        if (!IsSetupFailure(run.ExitCode, output)) return null;
        var p = PlatformOfArgs(def?.Args) ?? PlatformOfTask(run.TaskName);
        if (p is null) return null;
        var team = host.TeamName(wake.TeamId);
        if (team is null) return null;
        var changed = await ScriptChangedSafeAsync(wake.TeamId, run.TaskName, ct);
        var entry = Apply(wake.TeamId, team, p, new ReleaseCheckRun(ReleaseCheckRun.Ran, "", run.Id, run.ExitCode, output), changed, "watcher");
        if (!entry.Open) return null;
        return entry;
    }

    /// <summary>A setup failure: the release script's setup exit code, or any FAIL line in its output.</summary>
    public static bool IsSetupFailure(int? exitCode, string output) =>
        exitCode == SetupExitCode || exitCode is not 0 && Parse(output).Any(l => l.State == ReleaseCheckLine.Fail);

    // ------------------------------------------------------------------ the script changed

    /// <summary>
    /// The script-changed line's action: git_checkout_update on the check task's checkout. The line goes, and the check
    /// runs again, so its approval is asked as usual. Throws <see cref="ArgumentException"/> with the reason when the
    /// update was refused (uncommitted changes, another branch, no origin): the line stays.
    /// </summary>
    public async Task<string> UpdateCheckoutAsync(long teamId, string platform, CancellationToken ct)
    {
        var p = PlatformOf(platform);
        var team = host.TeamName(teamId) ?? throw new ArgumentException($"there is no team {teamId}");
        var message = await host.UpdateCheckoutAsync(teamId, TaskName(p), ct);
        if (Entry(teamId, p) is { } e)
            Post(teamId, team, p, e.State, [.. e.Lines.Where(l => l.Action != UpdateCheckoutAction)], e.Source, e.Result, e.RunId, e.ExitCode, e.AskId);
        CheckAgain(teamId, p);
        return message;
    }

    // ------------------------------------------------------------------ the lines

    /// <summary>Every non-blank line of the check's output: ok, FAIL, or kept as written. The RESULT line is the summary (<see cref="ParseWithResult"/>).</summary>
    public static IReadOnlyList<ReleaseCheckLine> Parse(string output) => ParseWithResult(output).Lines;

    public static (IReadOnlyList<ReleaseCheckLine> Lines, string? Result) ParseWithResult(string? output)
    {
        var lines = new List<ReleaseCheckLine>();
        string? result = null;
        foreach (var raw in (output ?? "").Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.Trim().Length == 0) continue;
            if (line.StartsWith("RESULT:", StringComparison.Ordinal)) { result = line["RESULT:".Length..].Trim(); continue; }
            lines.Add(ParseLine(line));
        }
        return (lines, result);
    }

    public static ReleaseCheckLine ParseLine(string line)
    {
        var state = Marker(line, "ok", ReleaseCheckLine.Ok) ?? Marker(line, "FAIL", ReleaseCheckLine.Fail);
        if (state is null) return new ReleaseCheckLine(ReleaseCheckLine.Other, "", line);
        var rest = line[(state == ReleaseCheckLine.Ok ? 2 : 4)..].Trim();
        if (rest.Length == 0) return new ReleaseCheckLine(ReleaseCheckLine.Other, "", line);
        var colon = rest.IndexOf(": ", StringComparison.Ordinal);
        if (colon < 0 && rest.EndsWith(':')) colon = rest.Length - 1;
        return colon <= 0
            ? new ReleaseCheckLine(state, rest, state == ReleaseCheckLine.Fail ? "(no message)" : "")
            : new ReleaseCheckLine(state, rest[..colon].Trim(), rest[(colon + 1)..].Trim());
    }

    /// <summary>The line's state when it starts with the marker followed by white space; null otherwise.</summary>
    private static string? Marker(string line, string marker, string state) =>
        line.StartsWith(marker, StringComparison.Ordinal) && line.Length > marker.Length && (line[marker.Length] is ' ' or '\t') ? state : null;

    // ------------------------------------------------------------------ the entries

    private ReleaseChecklistResult Post(long id, string team, string p, string state, IReadOnlyList<ReleaseCheckLine> lines, string source, string? result,
        long? runId, int? exitCode, long? askId)
    {
        var entry = new ReleaseChecklistResult(id, team, p, state, lines, source, result, runId, exitCode, askId,
            _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
        lock (_gate) _entries[(id, p)] = entry;
        Changed?.Invoke();
        return entry;
    }

    public static string PlatformOf(string? platform)
    {
        var p = platform?.Trim().ToLowerInvariant() ?? "";
        return Platforms.Contains(p) ? p : throw new ArgumentException("the platform is mac or linux");
    }

    /// <summary>"release-mac-check", "release-linux", "mac-release": the platform a task's name says, or null.</summary>
    public static string? PlatformOfTask(string? task)
    {
        var parts = (task ?? "").ToLowerInvariant().Split('-', '_', '.');
        return Platforms.FirstOrDefault(p => parts.Contains(p));
    }

    /// <summary>The value after --platform in a task's arguments (mac or linux), or null.</summary>
    public static string? PlatformOfArgs(IReadOnlyList<string>? args)
    {
        if (args is null) return null;
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            var value = a == "--platform" && i + 1 < args.Count ? args[i + 1] : a.StartsWith("--platform=", StringComparison.Ordinal) ? a["--platform=".Length..] : null;
            if (value is not null && Platforms.Contains(value.Trim().ToLowerInvariant())) return value.Trim().ToLowerInvariant();
        }
        return null;
    }

    private static string FirstLine(string text) => text.Replace("\r\n", "\n").Split('\n')[0].Trim();

    /// <summary>The host tasks' answer without its leading word ("refused: ..." is "...").</summary>
    private static string Plain(string text) => text.StartsWith("refused: ", StringComparison.Ordinal) ? text["refused: ".Length..] : text;
}

/// <summary>
/// The checklist's host in the app: the team's host tasks (<see cref="HostTaskService.RequestAsync"/>, so the person's
/// approval works as for any program), the checkout's git, and git_checkout_update (<see cref="TeamRepos.CheckoutUpdateAsync"/>).
/// </summary>
public sealed class HostTaskReleaseCheckHost(HostTaskService tasks, HostGit git, Func<long, string, TaskRepoInfo?> repoOf,
    Func<string, CancellationToken, Task<long?>> teamByName, Func<long, string, string, string, CancellationToken, Task<TeamGitResult>> checkoutUpdate) : IReleaseCheckHost
{
    /// <summary>How many lines of the check's log are read (the check writes one line per item, and a RESULT line).</summary>
    public const int OutputLines = 400;

    public async Task<long?> TeamIdAsync(string team, CancellationToken ct) =>
        long.TryParse(team, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? tasks.Store.TeamName(id) is null ? null : id : await teamByName(team, ct);

    public string? TeamName(long teamId) => tasks.Store.TeamName(teamId);

    public async Task<ReleaseCheckRun> RunAsync(long teamId, string task, string requester, string reason, CancellationToken ct)
    {
        // Always a real run: these programs check the machine's state now (sign-in, tools), which no earlier pass on the same files can vouch for.
        var asked = await tasks.RequestAsync(teamId, task, reason, requester, 0, 0, ct, reuse: false);
        switch (asked.Kind)
        {
            case RequestKind.Started:
            case RequestKind.Queued: // waits for the run ahead, then runs
            {
                var runId = asked.RunId!.Value;
                await tasks.WaitForRunAsync(runId).WaitAsync(ct);
                var r = tasks.Store.Run(runId);
                if (r is null || r.State == "refused" || r.ExitCode is null && !r.TimedOut && r.KilledBy is null)
                    return new ReleaseCheckRun(ReleaseCheckRun.Refused, $"{task} did not run (run {runId}): its checkout moved, a Connection could not be read, or it could not start", runId);
                return new ReleaseCheckRun(ReleaseCheckRun.Ran, asked.Text, runId, r.TimedOut || r.KilledBy is not null ? null : r.ExitCode,
                    HostTaskService.ReadTail(r.LogPath, OutputLines, 64 * 1024));
            }
            case RequestKind.Asked:
            case RequestKind.AlreadyWaiting:
                return new ReleaseCheckRun(ReleaseCheckRun.Asked, asked.Text, AskId: asked.AskId);
            default:
                return new ReleaseCheckRun(ReleaseCheckRun.Refused, asked.Text);
        }
    }

    public async Task<bool> ScriptChangedAsync(long teamId, string task, CancellationToken ct)
    {
        if (Checkout(teamId, task) is not { } info || string.IsNullOrWhiteSpace(info.BaseBranch)) return false;
        var g = new RepoGit(git, info.Path);
        var origin = "refs/remotes/origin/" + info.BaseBranch;
        var behind = await g.TryAsync(ct, "rev-list", "--count", "HEAD.." + origin);
        if (behind.ExitCode != 0 || !int.TryParse(behind.Stdout.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n <= 0) return false;
        var diff = await g.TryAsync(ct, "diff", "--quiet", "HEAD", origin, "--", ReleaseSetupChecklist.ReleaseScript);
        return diff.ExitCode == 1;
    }

    public async Task<string> UpdateCheckoutAsync(long teamId, string task, CancellationToken ct)
    {
        var info = Checkout(teamId, task) ?? throw new ArgumentException($"{task} does not run in one of the team's repositories: there is no checkout to update");
        var team = tasks.Store.TeamName(teamId) ?? throw new ArgumentException($"there is no team {teamId}");
        var r = await checkoutUpdate(teamId, team, info.Path, info.BaseBranch, ct);
        if (r.Outcome is "refused" or "fetch-failed") throw new ArgumentException($"checkout not updated: {r.Message}");
        return r.Message;
    }

    public string OutputOf(TaskWake wake) =>
        wake.Run?.LogPath is { } log && HostTaskService.ReadTail(log, OutputLines, 64 * 1024) is { Length: > 0 } all ? all : wake.Tail ?? "";

    /// <summary>The repository the task runs in, or null (no such task, or it runs in a folder outside the repositories).</summary>
    private TaskRepoInfo? Checkout(long teamId, string task) =>
        tasks.Store.Task(teamId, task) is { Def.Folder: null } t ? repoOf(teamId, t.Def.Repo) : null;
}
