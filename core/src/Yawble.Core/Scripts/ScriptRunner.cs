using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Launch;
using Yawble.Core.Sandboxing;

namespace Yawble.Core.Scripts;

/// <summary>What a script run is launched through: the sandbox launcher in the app; tests fake it.</summary>
public interface IScriptLauncher
{
    Task<LaunchOutcome> RunAsync(LaunchRequest request, CancellationToken ct);

    /// <summary>Asks a live launch to stop (by its run key); false when it is not live.</summary>
    bool Stop(string runKey);
}

/// <summary>The app's launcher as <see cref="IScriptLauncher"/>.</summary>
public sealed class SandboxScriptLauncher(SandboxLauncher launcher) : IScriptLauncher
{
    public Task<LaunchOutcome> RunAsync(LaunchRequest request, CancellationToken ct) => launcher.RunAsync(request, ct);

    public bool Stop(string runKey)
    {
        if (launcher.Registry.Get(runKey) is not { } live) return false;
        live.Stop();
        return true;
    }
}

/// <summary>
/// A script member's clone of its team's repositories, as an agent member has one: made or brought up to date before a
/// run, and what the run committed brought into the team repository after it. The team repositories in the app; tests fake it.
/// </summary>
public interface IScriptRepos
{
    /// <summary>Throws when the clone cannot be made ready (the run then fails with the reason and opens no sandbox).</summary>
    Task PrepareAsync(ScriptUse script, CancellationToken ct);

    /// <summary>Null when the run's commits are in the team repository (or there were none); else why they are not.</summary>
    Task<string?> BringBackAsync(ScriptUse script, CancellationToken ct);
}

/// <summary>The app's team repositories as <see cref="IScriptRepos"/>: the same steps as around an agent's run (Teams.TeamRepoRunner).</summary>
public sealed class TeamScriptRepos(Teams.TeamRepos repos) : IScriptRepos
{
    private static MemberRef Member(ScriptUse s) => new(s.MemberId, s.TeamId, s.Team, s.Member, MemberRole.Member);

    public async Task PrepareAsync(ScriptUse script, CancellationToken ct) => await repos.PrepareAsync(Member(script), ct);

    public async Task<string?> BringBackAsync(ScriptUse script, CancellationToken ct)
    {
        try
        {
            await repos.CheckAndScrubAsync(Member(script), ct);
            if ((await repos.FetchBackAsync(Member(script), ct)).Error is { } error) return error;
            // The app publishes, as after an agent's run; a failed push is reported and never fails the run.
            await repos.PublishAsync(Member(script), ct);
            return null;
        }
        catch (Exception e) when (e is Teams.GitException or IOException or UnauthorizedAccessException) { return e.Message; }
    }
}

/// <summary>What asking for a run did: started (its run), or not (a skipped or failed run recorded with the reason, or queued).</summary>
public sealed record ScriptStart(bool Started, long? RunId, string? Reason, bool Queued = false);

/// <summary>What a run of the working files (the designer's Run and Debug, a Test run) may set for itself.</summary>
/// <param name="Working">Run the working files, not the saved version.</param>
/// <param name="Settings">Setting values for this run only (a Test run's).</param>
/// <param name="Debug">A Debug run: it stops at the script's breakpoints (<see cref="ScriptDebugSession"/>).</param>
/// <param name="Files">
/// With <paramref name="Working"/>: the folder whose files run instead of the script's working files (the copy a turn of
/// the script's own Concierge is editing, for its Test run). No .git folder and no link in it is copied.
/// </param>
public sealed record ScriptRunOptions(bool Test = false, bool Working = false, JsonObject? Settings = null, JsonObject? TellReplies = null, bool Debug = false,
    string? Files = null);

/// <summary>
/// Runs scripts. A run is a team's: it is one Node.js process in the sandbox of the member that stands for the script
/// in that team (<see cref="ScriptUse"/>), launched like an agent of the team (<see cref="ScriptLaunch"/>), with
/// <see cref="ScriptBus"/> answering the Yawble module. Every team that uses a script runs the same saved version.
///
/// - What starts a run: a trigger aimed at the script's member, a tell to it, an agent of its team, or the person.
/// - One run per team's use of a script at a time (two teams may run the same script at once). A start while one goes is recorded as a skipped run; a folder trigger's fire is
///   queued instead, its file lists merged, and one run starts with them when the going run ends. What waits is kept,
///   so it runs at the next start when the app closed meanwhile.
/// - At most <c>limit</c> runs go at once (Settings > Scripts, 4 unless set), apart from the agents' run limit; later
///   ones wait their turn. A changed limit applies at once: a raised one starts waiting runs, a lowered one lets the
///   runs going finish.
/// - A run has no timeout unless its script has one; time spent waiting on an agent, on the person or for the
///   heavy-work lease does not count.
/// - When a run ends, however it ends, the calls it left waiting end too and the heavy-work lease it held is given back.
/// - A trigger, tell or agent run cut off by the app closing starts again from the top at the next start, at most
///   <see cref="MaxRestarts"/> times in a row; a run from the designer does not.
/// - Three failed runs in a row open one decision; a success starts the count again.
/// - A Debug run (the person's, from the window) stops at the script's breakpoints: its helper inside the run's process
///   talks to the run's <see cref="ScriptDebugSession"/> through the run's bus. While it is paused its timeout clock is
///   stopped; paused for 30 minutes with nothing done, it is stopped. No other run stops at a breakpoint. The app
///   closing ends a Debug run; it is never started again.
/// </summary>
public sealed class ScriptRunner : IScriptMemberHost, IScriptMemberRuns
{
    public const int MaxRestarts = 6;
    public const int FailuresForDecision = 3;
    public const string NoSavedVersion = "the script has no saved version yet: open it and press Save";
    public const string AlreadyRunning = "a run of this script is going";

    private readonly ScriptStore _store;
    private readonly ScriptFolders _folders;
    private readonly IScriptLauncher _launcher;
    private readonly INodeProgram _node;
    private readonly Func<int> _limit;
    private readonly string _exportRoot;
    private readonly TimeProvider _clock;
    private readonly Action<string>? _log;
    private readonly CancellationTokenSource _stopping = new();
    private readonly Lock _lock = new();
    private readonly Dictionary<long, Live> _running = [];                                  // by use
    private readonly Dictionary<long, List<ScriptFolderQueue.Entry>> _queued = [];         // by use
    private readonly ConcurrentDictionary<long, Task> _background = new();                  // by run
    private readonly LinkedList<TaskCompletionSource> _waitingForSlot = new();
    private int _slotsInUse;

    /// <param name="limit">How many script runs may go at once (Settings > Scripts), read at each start and each end of a run.</param>
    /// <param name="exportRoot">Where each run's files are laid out before its launch copies them into its sandbox.</param>
    public ScriptRunner(ScriptStore store, ScriptFolders folders, IScriptLauncher launcher, INodeProgram node, Func<int> limit, string exportRoot,
        TimeProvider? clock = null, Action<string>? log = null)
    {
        _store = store;
        _folders = folders;
        _launcher = launcher;
        _node = node;
        _limit = limit;
        _exportRoot = exportRoot;
        _clock = clock ?? TimeProvider.System;
        _log = log;
    }

    /// <summary>The calls a run makes beyond itself (tell, integrations, host tasks, heavy work); null: those calls are unknown.</summary>
    public IScriptCalls? Calls { get; set; }

    public IScriptDecisions? Decisions { get; set; }

    /// <summary>
    /// The memory budget's start gate (Scheduling.RunMemoryGate.TryStart): a run with a free script slot still waits while it
    /// answers a wait; a null answer counts the start. Asked only when a run would start: at a start, at the end of a run
    /// and on <see cref="LimitChanged"/>. Null: never waits for memory.
    /// </summary>
    public Func<Scheduling.MemoryWait?>? MemoryGate { get; set; }

    /// <summary>
    /// The kernel memory hold (Scheduling.KernelHoldGate): while it answers a hold no run starts, whatever the slots and the
    /// memory budget; it is asked before <see cref="MemoryGate"/>, so a held start counts nothing there. Asked when
    /// <see cref="MemoryGate"/> is. Null: never held.
    /// </summary>
    public Func<Ops.KernelMemoryHold?>? KernelHold { get; set; }

    /// <summary>How long a paused Debug run may sit with nothing done before it is stopped (30 minutes; tests shorten it).</summary>
    public TimeSpan DebugIdleLimit { get; init; } = ScriptDebugSession.IdleLimit;

    /// <summary>The script members' clones of their teams' repositories; null: a run has no clone (its working folder is empty).</summary>
    public IScriptRepos? Repos { get; set; }

    /// <summary>A run's output as it arrives (run id, text).</summary>
    public event Action<long, string>? Output;

    /// <summary>A run started, or ended (run id).</summary>
    public event Action<long>? RunChanged;

    /// <summary>A Debug run paused, or went on (its session; <see cref="ScriptDebugSession.Paused"/> says which).</summary>
    public event Action<ScriptDebugSession>? DebugChanged;

    /// <summary>A Debug run found a breakpoint on a line that cannot hold one and the script's breakpoint moved (script id).</summary>
    public event Action<long>? BreakpointsChanged;

    /// <summary>The session of a going Debug run; null when the run is not going or is no Debug run.</summary>
    public ScriptDebugSession? DebugOf(long runId)
    {
        lock (_lock) return _running.Values.FirstOrDefault(l => l.RunId == runId)?.Debug;
    }

    /// <summary>The session of the going Debug run of a team's use of a script; null when it has none.</summary>
    public ScriptDebugSession? DebugOfUse(long useId)
    {
        lock (_lock) return _running.GetValueOrDefault(useId)?.Debug;
    }

    /// <summary>The sessions of the script's going Debug runs, in whichever teams (breakpoints are the script's: each takes a change).</summary>
    public IReadOnlyList<ScriptDebugSession> DebugsOfScript(long scriptId)
    {
        lock (_lock) return [.. _running.Values.Where(l => l.ScriptId == scriptId && l.Debug is not null).Select(l => l.Debug!)];
    }

    /// <summary>A going Debug run of the script, a paused one first; null when it has none.</summary>
    public ScriptDebugSession? DebugOfScript(long scriptId) =>
        DebugsOfScript(scriptId).OrderBy(d => d.Paused is null ? 1 : 0).FirstOrDefault();

    /// <summary>What a going run holds, in words: its run slot, and what its bus still serves for it (the heavy-work lease, calls that wait).</summary>
    public IReadOnlyList<string> Holding(long runId)
    {
        Live? live;
        lock (_lock) live = _running.Values.FirstOrDefault(l => l.RunId == runId);
        if (live is null) return [];
        return [.. live.HasSlot ? new[] { $"one of the {Math.Max(1, _limit())} script run slots" } : [], .. live.Bus?.Holding() ?? []];
    }

    /// <summary>Whether a run of this use (a team's use of a script) goes.</summary>
    public bool IsRunning(long useId) { lock (_lock) return _running.ContainsKey(useId); }

    /// <summary>Whether a run of the script goes in any team.</summary>
    public bool IsScriptRunning(long scriptId) { lock (_lock) return _running.Values.Any(l => l.ScriptId == scriptId); }

    /// <summary>Waits for every run going and the queued ones they start (tests; the app's stop).</summary>
    public async Task WhenIdleAsync()
    {
        while (_background.Values.ToArray() is { Length: > 0 } tasks)
        {
            if (tasks.All(t => t.IsCompleted)) await Task.Delay(1);
            else await Task.WhenAll(tasks);
        }
    }

    // ------------------------------------------------------------------ the bus's ways in

    public bool IsScriptMember(long memberId) => _store.IsScriptMember(memberId);

    /// <summary>A trigger fired at a script's member (called inside the bus's gate: it never waits for the run).</summary>
    public TriggerFire FireScript(MemberRef member, string source, JsonObject payload, bool queueWhileBusy = false)
    {
        if (_store.OfMember(member.Id) is not { } script) return new TriggerFire("skipped", null, "the member has no script");
        var start = Start(script.Id, source, TriggerInput(payload), queueFolderChange: queueWhileBusy ? (source, payload) : null);
        return start.Queued ? new TriggerFire("queued", null, null)
            : start.Started ? new TriggerFire("fired", null, null, start.RunId)
            : new TriggerFire("skipped", null, start.Reason, start.RunId);
    }

    /// <summary>A bus run of a script's member: a tell to it runs the script with the tell's text; the person's answer to its failure decision runs nothing.</summary>
    public async Task<RunResult> RunForBusAsync(RunContext run, CancellationToken ct)
    {
        if (_store.OfMember(run.Member.Id) is not { } script) return RunResult.Fail("the member has no script");
        if (_store.FailureDecision(script.Id) is { } decision && run.Items.All(i => i.CausationSeq == decision))
        {
            _store.SetFailureDecision(script.Id, null);
            return RunResult.Ok;
        }
        var start = Start(script.Id, "tell", new JsonObject { ["kind"] = "tell", ["text"] = run.Prompt });
        if (!start.Started || start.RunId is not { } runId) return RunResult.Fail(start.Reason ?? "the script did not start");
        if (_background.TryGetValue(runId, out var task)) await task.WaitAsync(ct);
        var ended = _store.Run(runId);
        return ended?.Status == ScriptRunStatus.Succeeded ? RunResult.Ok
            : RunResult.Fail($"script run {runId} {ended?.Status ?? "is gone"}" + (ended?.Reason is { } r ? ": " + r : ""));
    }

    /// <summary>A trigger's payload as a script's <c>trigger</c>: the payload, with its kind when the payload names none.</summary>
    public static JsonObject TriggerInput(JsonObject payload)
    {
        var input = (JsonObject)payload.DeepClone();
        if (input["kind"] is null) input["kind"] = input.ContainsKey("root") ? "folder" : input.ContainsKey("event") ? "event" : "trigger";
        return input;
    }

    // ------------------------------------------------------------------ starting and stopping

    /// <summary>Starts a run in the background and returns at once.</summary>
    /// <param name="startedBy">"trigger:&lt;id&gt;", "tell", "agent:&lt;member&gt;", "person", "concierge", "program:&lt;name&gt;", or for a Test run "test:concierge", "test:script-concierge" (the script's own Concierge) or "test:program:&lt;name&gt;" ("test": one whose starter is not known).</param>
    /// <param name="queueFolderChange">A folder trigger's fire: queued while a run goes, not skipped.</param>
    /// <param name="useId">The team's use of the script (<see cref="ScriptUse.Id"/>): a run is always a team's.</param>
    public ScriptStart Start(long useId, string startedBy, JsonNode? input, ScriptRunOptions? options = null,
        (string Source, JsonObject Payload)? queueFolderChange = null, int restarts = 0, long? restartOf = null)
    {
        options ??= new ScriptRunOptions();
        if (_store.Use(useId) is not { } script) return new ScriptStart(false, null, "there is no such script on that team");
        Live live;
        long runId;
        lock (_lock)
        {
            if (_running.ContainsKey(useId))
            {
                if (queueFolderChange is { } change)
                {
                    var waiting = ScriptFolderQueue.Merge(_queued.GetValueOrDefault(useId) ?? [], change.Source, change.Payload, _log);
                    _queued[useId] = waiting;
                    _store.SetFolderQueue(useId, ScriptFolderQueue.ToJson(waiting)); // kept, so the app closing does not lose them
                    return new ScriptStart(false, null, null, Queued: true);
                }
                var skipped = _store.StartRun(useId, startedBy, input, script.SavedCommit, options.Test, options.Working,
                    status: ScriptRunStatus.Skipped, reason: AlreadyRunning);
                return new ScriptStart(false, skipped, AlreadyRunning);
            }
            if (!options.Working && script.SavedCommit is null)
            {
                var failed = _store.StartRun(useId, startedBy, input, null, options.Test, false, status: ScriptRunStatus.Failed, reason: NoSavedVersion);
                RunChanged?.Invoke(failed);
                return new ScriptStart(false, failed, NoSavedVersion);
            }
            runId = _store.StartRun(useId, startedBy, input, options.Working ? null : script.SavedCommit, options.Test, options.Working, restarts, debug: options.Debug);
            live = new Live(runId, script.ScriptId, _clock, CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token));
            _running[useId] = live;
        }
        RunChanged?.Invoke(runId);
        var task = Task.Run(() => ExecuteAsync(script, runId, startedBy, input, options, live, restartOf));
        _background[runId] = task;
        _ = task.ContinueWith(_ => _background.TryRemove(runId, out Task? _), TaskScheduler.Default);
        return new ScriptStart(true, runId, null);
    }

    /// <summary>Stops a going run; false when it is not going.</summary>
    public bool Stop(long runId)
    {
        Live? live;
        lock (_lock) live = _running.Values.FirstOrDefault(l => l.RunId == runId);
        if (live is null) return false;
        live.End(ScriptRunStatus.Stopped, _launcher);
        return true;
    }

    /// <summary>
    /// At the app's start: every run the last core left going is recorded as interrupted, and a trigger, tell or agent run
    /// is started again from the top with the same input. Returns the runs started.
    /// </summary>
    public IReadOnlyList<long> ResumeInterrupted()
    {
        var started = new List<long>();
        foreach (var run in _store.RunningRuns())
        {
            var restartable = !run.Test && !run.Working && !run.Debug && (run.StartedBy == "tell" || run.StartedBy.StartsWith("trigger:", StringComparison.Ordinal)
                || run.StartedBy.StartsWith("agent:", StringComparison.Ordinal));
            if (!restartable)
            {
                _store.EndRun(run.Id, ScriptRunStatus.Interrupted, null,
                    run.Debug ? "the app closed while this Debug run was going; it is not started again" : "the app closed while this run was going");
                continue;
            }
            if (run.Restarts >= MaxRestarts)
            {
                _store.EndRun(run.Id, ScriptRunStatus.Failed, null, $"the app closed while this run was going, {MaxRestarts + 1} times in a row; it is not started again");
                continue;
            }
            _store.EndRun(run.Id, ScriptRunStatus.Interrupted, null, "the app closed while this run was going; it starts again from the top");
            if (Start(run.UseId, run.StartedBy, run.Input, restarts: run.Restarts + 1, restartOf: run.Id) is { Started: true, RunId: { } id }) started.Add(id);
        }
        // Folder fires that waited for a run when the app closed: they run now (after the run that starts again, if one does).
        foreach (var useId in _store.UsesWithFolderQueue())
        {
            var waiting = ScriptFolderQueue.FromJson(_store.FolderQueue(useId));
            _store.SetFolderQueue(useId, null);
            foreach (var entry in waiting)
                if (Start(useId, entry.Source, TriggerInput(entry.Payload()), queueFolderChange: (entry.Source, entry.Payload())) is { Started: true, RunId: { } id })
                    started.Add(id);
        }
        return started;
    }

    /// <summary>The app is closing: going runs end and stay recorded as going, so the next start sees them (<see cref="ResumeInterrupted"/>).</summary>
    public async Task StopAsync()
    {
        _stopping.Cancel();
        try { await WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(15)); }
        catch (TimeoutException) { }
    }

    // ------------------------------------------------------------------ one run

    private async Task ExecuteAsync(ScriptUse script, long runId, string startedBy, JsonNode? input, ScriptRunOptions options, Live live, long? restartOf)
    {
        var export = Path.Combine(_exportRoot, runId.ToString(CultureInfo.InvariantCulture));
        ScriptLaunch? launch = null;
        var haveSlot = false;
        string status = ScriptRunStatus.Failed;
        string? reason = null;
        int? exitCode = null;
        var leftGoing = false;
        var prepared = false;
        try
        {
            haveSlot = await TakeSlotAsync(runId, live);
            live.HasSlot = haveSlot;
            if (options.Test) _store.SavedClearTest(script.Id);
            if (options is { Working: true, Files: { } copy }) ScriptWorkingCopy.CopyTree(copy, export);
            else await _folders.ExportAsync(script.Key, options.Working ? null : script.SavedCommit, export, live.Token);
            if (Repos is { } clones) await clones.PrepareAsync(script, live.Token);
            prepared = true;
            var manifest = ScriptManifest.Parse(File.ReadAllText(Path.Combine(export, ScriptManifest.File)));
            // What started the run must be a kind script.json accepts. The person's own Run and a Test run always may.
            if (StartKind(startedBy, input) is { } kind && !manifest.Triggers.Contains(kind))
                throw new ScriptProblem($"{script.Name} does not accept a start by {kind}: its script.json accepts {string.Join(", ", manifest.Triggers)}");
            var settings = manifest.Effective(Merged(_store.Settings(script.MemberId), options.Settings));
            var context = new ScriptRunContext(runId, script, input, settings, options.Test, options.TellReplies, restartOf);
            launch = new ScriptLaunch(export, manifest.Main, _node, bytes => OnOutput(live, bytes, error: false), debug: options.Debug,
                errorOutput: bytes => OnOutput(live, bytes, error: true));
            live.Launch = launch;
            var debug = options.Debug ? DebugSession(script, runId, live) : null;
            var bus = new ScriptBus(context, _store, Calls, live, live.Token, debug) { Reported = () => RunChanged?.Invoke(runId), Returned = live.OnReturned };
            lock (_lock)
            {
                live.Bus = bus;
                live.Debug = debug;
            }
            using var timeout = WatchTimeout(script, live);
            var outcome = await _launcher.RunAsync(new LaunchRequest(script.Team, script.Member, RunKind.Headless, "script", null, Probe: launch, Tools: bus), live.Token);
            exitCode = outcome.Exit?.ExitCode;
            live.EndCalls(); // the process is gone: what its calls still wait for or hold (a lease, a request to the person) is let go
            // The script returned and Node.js was exiting on its own with exit code 0 (the module said so before the
            // process ended), and Node.js wrote nothing to standard error after that: a code other than 0 reported then
            // is not the script's failure. Its run succeeds, and its output names the code the sandbox reported.
            var end = outcome.End;
            if (live.Ended is null && end == RunEnd.Failed && outcome.Exit is { Limit: null } && live.ReturnedQuietly())
            {
                OnText(live, $"\n[yawble] the script returned normally; the sandbox then reported exit code {exitCode} with no message, so the run counts as succeeded\n");
                (end, exitCode) = (RunEnd.Completed, 0);
            }
            (string Status, string? Reason) ended = live.Ended is { } asked
                ? (asked, AskedReason(asked, script, live))
                : end switch
                {
                    RunEnd.Completed => (ScriptRunStatus.Succeeded, null),
                    RunEnd.Stopped => (ScriptRunStatus.Stopped, "stopped"),
                    RunEnd.Interrupted => (ScriptRunStatus.Interrupted, outcome.Reason),
                    // A hard limit the run was stopped on is its reason, word for word.
                    RunEnd.Failed when outcome.Exit?.Limit is not null && outcome.Reason is { } limit => (ScriptRunStatus.Failed, limit),
                    RunEnd.Failed => (ScriptRunStatus.Failed, LastErrorLine(live) ?? $"it ended with exit code {exitCode}"),
                    _ => (ScriptRunStatus.Failed, outcome.Reason ?? outcome.End.ToString()),
                };
            (status, reason) = ended;
            // What the run committed in its clone goes into the team repository, as after an agent's run. Work that could
            // not be brought in fails a run that otherwise succeeded, with the reason.
            if (prepared && Repos is { } repos && outcome.End != RunEnd.StartFailed && !_stopping.IsCancellationRequested
                && await repos.BringBackAsync(script, CancellationToken.None) is { } notIn)
            {
                OnText(live, $"\n[yawble] the script's branch was not brought into the team repository: {notIn}\n");
                if (status == ScriptRunStatus.Succeeded) (status, reason) = (ScriptRunStatus.Failed, "its branch was not brought into the team repository: " + notIn);
            }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { status = ScriptRunStatus.Interrupted; reason = "the app closed while this run was going"; }
        catch (OperationCanceledException) { status = live.Ended ?? ScriptRunStatus.Stopped; reason = AskedReason(status, script, live); }
        catch (ScriptProblem e) { reason = e.Message; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Teams.GitException or InvalidOperationException or ArgumentException)
        {
            reason = "the run could not be prepared: " + e.Message;
        }
        finally
        {
            live.EndCalls();
            live.Debug?.Dispose(); // nothing waits on a run that is over; a paused one is no longer paused
            launch?.CleanUp();
            try { if (Directory.Exists(export)) Directory.Delete(export, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            FlushLog(live, final: true);
            // The app is closing: the run stays recorded as going, and the next start records it as interrupted and,
            // for a trigger, tell or agent run, starts it again.
            leftGoing = _stopping.IsCancellationRequested && status == ScriptRunStatus.Interrupted;
            if (!leftGoing) _store.EndRun(runId, status, exitCode, reason);
            if (haveSlot) ReleaseSlot();
            List<ScriptFolderQueue.Entry>? queued;
            lock (_lock)
            {
                _running.Remove(script.Id);
                _queued.Remove(script.Id, out queued);
            }
            live.Dispose();
            if (!leftGoing)
            {
                _store.SetFolderQueue(script.Id, null);
                RunChanged?.Invoke(runId);
                if (!options.Test && !options.Working) await AfterRunAsync(script, status);
                foreach (var entry in queued ?? [])
                    Start(script.Id, entry.Source, TriggerInput(entry.Payload()));
            }
        }
    }

    /// <summary>
    /// The kind of start script.json's <c>triggers</c> speaks of: tell, agent, or a trigger's own kind (every, cron, once,
    /// folder, event). Null for a start that list does not govern (the person's Run, a Test run, the Concierge's).
    /// </summary>
    public static string? StartKind(string startedBy, JsonNode? input)
    {
        if (startedBy == "tell") return "tell";
        if (startedBy.StartsWith("agent:", StringComparison.Ordinal)) return "agent";
        if (!startedBy.StartsWith("trigger:", StringComparison.Ordinal)) return null;
        var kind = (input as JsonObject)?["kind"] is JsonValue v && v.TryGetValue<string>(out var k) ? k : null;
        return kind is not null && ScriptManifest.TriggerKinds.Contains(kind) ? kind : null;
    }

    /// <summary>Why a run the runner itself ended (Stop, its timeout, a Debug run left paused) ended.</summary>
    private static string AskedReason(string status, ScriptUse script, Live live) =>
        live.EndReason ?? (status == ScriptRunStatus.TimedOut ? $"it passed its timeout of {script.TimeoutMin} min" : "stopped");

    /// <summary>A Debug run's session: its script's breakpoints as they are now, the run's clock, and the stop of a run left paused.</summary>
    private ScriptDebugSession DebugSession(ScriptUse script, long runId, Live live)
    {
        var session = new ScriptDebugSession(runId, script.ScriptId, _store.Breakpoints(script.ScriptId), live, _clock,
            idle: () => live.End(ScriptRunStatus.Stopped, _launcher, ScriptDebugSession.IdleReason)) { IdleAfter = DebugIdleLimit };
        session.Holding = () => Holding(runId);
        session.Changed += s => DebugChanged?.Invoke(s);
        // A breakpoint on a line that cannot hold one is kept where the run put it, when it is still where the run found it.
        session.Moved += (_, from, to) =>
        {
            if (_store.MoveBreakpoint(script.ScriptId, from.Path, from.Line, to)) BreakpointsChanged?.Invoke(script.ScriptId);
        };
        return session;
    }

    private static JsonObject Merged(JsonObject stored, JsonObject? forThisRun)
    {
        var all = (JsonObject)stored.DeepClone();
        foreach (var (name, value) in forThisRun ?? []) all[name] = value?.DeepClone();
        return all;
    }

    /// <summary>Three failed runs in a row open one decision; a success closes the count.</summary>
    private async Task AfterRunAsync(ScriptUse script, string status)
    {
        try
        {
            if (status == ScriptRunStatus.Succeeded) { _store.SetFailureDecision(script.Id, null); return; }
            if (Decisions is null || _store.FailureDecision(script.Id) is not null || _store.FailuresInARow(script.Id) < FailuresForDecision) return;
            var last = _store.Runs(script.Id, 1).FirstOrDefault();
            var seq = await Decisions.OpenFailureDecisionAsync(script.MemberId, $"The script {script.Name} failed {FailuresForDecision} times in a row",
                $"Its last run ({last?.Id}) ended {last?.Status}: {last?.Reason ?? "no reason given"}. Open the script to see its runs.", CancellationToken.None);
            if (seq is not null) _store.SetFailureDecision(script.Id, seq);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { _log?.Invoke($"script {script.Key}: the failure decision could not be opened: {e.Message}"); }
    }

    // ------------------------------------------------------------------ the limit

    private async Task<bool> TakeSlotAsync(long runId, Live live)
    {
        TaskCompletionSource? turn = null;
        Scheduling.MemoryWait? memory = null;
        Ops.KernelMemoryHold? hold;
        lock (_lock)
        {
            hold = KernelHold?.Invoke();
            if (hold is null && _slotsInUse < Math.Max(1, _limit()) && (memory = MemoryGate?.Invoke()) is null) { _slotsInUse++; return true; }
            turn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waitingForSlot.AddLast(turn);
        }
        OnText(live, (hold?.Text ?? memory?.Text ?? "waiting for a script slot") + "\n");
        try { await turn.Task.WaitAsync(live.Token); }
        catch (OperationCanceledException)
        {
            lock (_lock)
            {
                if (_waitingForSlot.Remove(turn)) throw;
            }
            // The slot was handed over as the wait was cancelled: it is this run's, and is given back in the caller's finally.
            ReleaseSlot();
            throw;
        }
        return true;
    }

    private void ReleaseSlot()
    {
        lock (_lock)
        {
            // Over a lowered limit the slot is not passed on: the runs going finish, and the queue moves once fewer go than the limit.
            // Over the memory budget it is not passed on either: the next run starts once memory frees (LimitChanged).
            // Under the kernel memory hold it is not passed on: the next run starts when the hold ends (LimitChanged).
            if (_slotsInUse <= Math.Max(1, _limit()) && _waitingForSlot.First is { } next && MayStart())
            {
                _waitingForSlot.RemoveFirst();
                next.Value.TrySetResult(); // the slot passes to the next run
            }
            else _slotsInUse--;
        }
    }

    /// <summary>
    /// The limit changed, or the runs' memory was measured again: runs that wait for a slot start now when a raised limit
    /// has room for them and the memory budget allows a start.
    /// </summary>
    public void LimitChanged()
    {
        lock (_lock)
        {
            var limit = Math.Max(1, _limit());
            while (_slotsInUse < limit && _waitingForSlot.First is { } next && MayStart())
            {
                _waitingForSlot.RemoveFirst();
                _slotsInUse++;
                next.Value.TrySetResult();
            }
        }
    }

    /// <summary>Under the lock. Neither the kernel memory hold nor the memory budget holds a start (a true answer counts it at the memory gate).</summary>
    private bool MayStart() => KernelHold?.Invoke() is null && MemoryGate?.Invoke() is null;

    // ------------------------------------------------------------------ output and the timeout

    /// <summary>Standard output or standard error as it arrives: each has its own decoder, and both go to the run's log in arrival order.</summary>
    private void OnOutput(Live live, ReadOnlyMemory<byte> bytes, bool error)
    {
        string text;
        var decoder = error ? live.ErrorDecoder : live.Decoder;
        lock (decoder)
        {
            var chars = new char[decoder.GetCharCount(bytes.Span, flush: false)];
            var n = decoder.GetChars(bytes.Span, chars, flush: false);
            text = new string(chars, 0, n);
        }
        OnText(live, text, error);
    }

    private void OnText(Live live, string text, bool error = false)
    {
        if (text.Length == 0) return;
        lock (live.Pending)
        {
            live.Pending.Append(text);
            if (error)
            {
                live.ErrorTail.Append(text);
                if (live.ErrorTail.Length > 8192) live.ErrorTail.Remove(0, live.ErrorTail.Length - 4096);
                if (live.ReturnedCode is not null) live.ErrorAfterReturn = true;
            }
        }
        Output?.Invoke(live.RunId, text);
        if (FlushLog(live, final: false)) return;
        // Not enough gathered yet: it is written shortly, whether or not more output comes.
        if (Interlocked.Exchange(ref live.FlushScheduled, 1) == 0)
            _ = Task.Delay(FlushEvery).ContinueWith(_ => { Interlocked.Exchange(ref live.FlushScheduled, 0); FlushLog(live, final: true); }, TaskScheduler.Default);
    }

    private static readonly TimeSpan FlushEvery = TimeSpan.FromMilliseconds(300);

    /// <summary>Writes the output gathered so far to the run's log: when enough has gathered, shortly after any output, and at the end. False: not written yet.</summary>
    private bool FlushLog(Live live, bool final)
    {
        string text;
        lock (live.Pending)
        {
            if (!final && live.Pending.Length < 4096) return false;
            if (live.Pending.Length == 0) return true;
            text = live.Pending.ToString();
            live.Pending.Clear();
        }
        // In order: a late write of an earlier part must not land after a later part's.
        lock (live.LogLock) _store.AppendLog(live.RunId, text);
        return true;
    }

    /// <summary>
    /// Why a failed run failed, from its standard error only (what log() and console.log print is never the reason): the
    /// last line that reads like an error ("TypeError: ...", Node.js's "Warning: Detected unsettled top-level await ..."),
    /// else its last line that is neither a stack frame, a code frame's caret, Node.js's version line nor one of Node.js's
    /// own process warnings (an experimental feature's two lines); null when none is left.
    /// </summary>
    private static string? LastErrorLine(Live live)
    {
        string tail;
        lock (live.Pending) tail = live.ErrorTail.ToString();
        return LastErrorLine(tail);
    }

    internal static string? LastErrorLine(string standardError)
    {
        var lines = standardError.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var error = lines.LastOrDefault(l => (l.Contains("Error", StringComparison.Ordinal) || l.StartsWith("Warning: ", StringComparison.Ordinal))
            && !l.StartsWith("at ", StringComparison.Ordinal) && !NodeWarning(l));
        var line = error ?? lines.LastOrDefault(l => !l.StartsWith("at ", StringComparison.Ordinal) && !l.StartsWith("Node.js v", StringComparison.Ordinal)
            && !NodeWarning(l) && l.Trim('^', '~') != "");
        return line is { Length: > 300 } ? line[..300] : line;
    }

    /// <summary>"(node:4242) [UNDICI-EHPA] Warning: ..." and the "(Use `node --trace-warnings ...`" line after it.</summary>
    private static bool NodeWarning(string line) =>
        System.Text.RegularExpressions.Regex.IsMatch(line, @"^\(node:\d+\) ") || line.StartsWith("(Use `node --trace-", StringComparison.Ordinal);

    /// <summary>Ends the run as timed out once the time it spent not waiting passes its script's timeout; null when the script has none.</summary>
    private IDisposable? WatchTimeout(ScriptUse script, Live live)
    {
        if (script.TimeoutMin is not { } minutes) return null;
        var limit = TimeSpan.FromMinutes(minutes);
        var stop = CancellationTokenSource.CreateLinkedTokenSource(live.Token);
        _ = Task.Run(async () =>
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), _clock, stop.Token);
                    if (live.Worked() >= limit) { live.End(ScriptRunStatus.TimedOut, _launcher); return; }
                }
            }
            catch (OperationCanceledException) { }
        });
        return stop;
    }

    /// <summary>A going run.</summary>
    private sealed class Live(long runId, long scriptId, TimeProvider clock, CancellationTokenSource cancel) : IScriptWaits, IDisposable
    {
        // Elapsed time, not times of day: setting the computer's clock neither ends the run nor gives it more time.
        private readonly long _began = clock.GetTimestamp();
        private readonly Lock _waitLock = new();
        private TimeSpan _waited;
        private int _waiting;
        private long _waitBegan;

        public long RunId => runId;
        public long ScriptId => scriptId;
        public CancellationToken Token => cancel.Token;
        public ScriptLaunch? Launch { get; set; }
        public ScriptBus? Bus { get; set; }
        public ScriptDebugSession? Debug { get; set; }
        public bool HasSlot { get; set; }
        public Decoder Decoder { get; } = Encoding.UTF8.GetDecoder();
        public Decoder ErrorDecoder { get; } = Encoding.UTF8.GetDecoder();
        public Lock LogLock { get; } = new();
        public StringBuilder Pending { get; } = new();

        /// <summary>The end of its standard error (guarded by <see cref="Pending"/>): where a failed run's reason is found.</summary>
        public StringBuilder ErrorTail { get; } = new();
        public int FlushScheduled;

        /// <summary>The exit code the module said Node.js is exiting with, once the script returned; null until then (guarded by <see cref="Pending"/>).</summary>
        public int? ReturnedCode { get; private set; }

        /// <summary>Standard error arrived after the script returned (guarded by <see cref="Pending"/>).</summary>
        public bool ErrorAfterReturn { get; set; }

        public void OnReturned(int exitCode)
        {
            lock (Pending) ReturnedCode ??= exitCode;
        }

        /// <summary>The script returned with exit code 0 and nothing was written to standard error after that.</summary>
        public bool ReturnedQuietly()
        {
            lock (Pending) return ReturnedCode == 0 && !ErrorAfterReturn;
        }

        /// <summary>Set when the person stopped it or it timed out: what its status is to be.</summary>
        public string? Ended { get; private set; }

        /// <summary>Why, when the one who ended it gave a reason of its own.</summary>
        public string? EndReason { get; private set; }

        public void End(string status, IScriptLauncher launcher, string? reason = null)
        {
            if (Ended is null) (Ended, EndReason) = (status, reason);
            // A launch that reached its sandbox is stopped there; one still being prepared is cancelled.
            if (Launch?.RunKey is not { } key || !launcher.Stop(key)) cancel.Cancel();
        }

        /// <summary>The time the run has gone, without the time it spent waiting.</summary>
        public TimeSpan Worked()
        {
            lock (_waitLock)
            {
                var now = clock.GetTimestamp();
                return clock.GetElapsedTime(_began, now) - _waited - (_waiting > 0 ? clock.GetElapsedTime(_waitBegan, now) : TimeSpan.Zero);
            }
        }

        public IDisposable Waiting()
        {
            lock (_waitLock)
            {
                if (_waiting++ == 0) _waitBegan = clock.GetTimestamp();
            }
            return new Wait(this);
        }

        private void Resumed()
        {
            lock (_waitLock)
            {
                if (--_waiting == 0) _waited += clock.GetElapsedTime(_waitBegan);
            }
        }

        /// <summary>
        /// The run is over: its token ends, so a call the script left waiting (a tell, a request to the person, the
        /// lease's queue) ends with it and what it held is given back.
        /// </summary>
        public void EndCalls()
        {
            try { cancel.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        public void Dispose() => cancel.Dispose();

        private sealed class Wait(Live owner) : IDisposable
        {
            private int _done;
            public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) owner.Resumed(); }
        }
    }
}

/// <summary>The failure decision as a bus decision card from the script's member (Needs you), outside any run.</summary>
public sealed class BusScriptDecisions(BusEngine bus) : IScriptDecisions
{
    public async Task<long?> OpenFailureDecisionAsync(long memberId, string summary, string details, CancellationToken ct) =>
        await bus.OpenMemberDecisionAsync(memberId, new DecisionAsk(summary, summary,
        [
            new DecisionOption("Keep it running", "Keep running; I have looked at the failures."),
            new DecisionOption("I will fix the script", "I will fix the script or its settings."),
        ], details), ct);
}

/// <summary>Where the sandbox launcher is off on this computer: every run fails to start with the reason.</summary>
public sealed class NoScriptLauncher(string? problem) : IScriptLauncher
{
    public Task<LaunchOutcome> RunAsync(LaunchRequest request, CancellationToken ct) => Task.FromResult(
        new LaunchOutcome("none", RunEnd.StartFailed, "scripts cannot run on this computer: " + (problem ?? "the sandbox is not available"), null, []));

    public bool Stop(string runKey) => false;
}
