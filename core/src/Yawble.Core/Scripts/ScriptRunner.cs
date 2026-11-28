using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Launch;
using Yawble.Core.Sandboxing;
using Yawble.Core.Workflows.Running;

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
    Task PrepareAsync(ScriptRow script, CancellationToken ct);

    /// <summary>Null when the run's commits are in the team repository (or there were none); else why they are not.</summary>
    Task<string?> BringBackAsync(ScriptRow script, CancellationToken ct);
}

/// <summary>The app's team repositories as <see cref="IScriptRepos"/>: the same steps as around an agent's run (Teams.TeamRepoRunner).</summary>
public sealed class TeamScriptRepos(Teams.TeamRepos repos) : IScriptRepos
{
    private static MemberRef Member(ScriptRow s) => new(s.MemberId, s.TeamId, s.Team, s.Member, MemberRole.Member);

    public async Task PrepareAsync(ScriptRow script, CancellationToken ct) => await repos.PrepareAsync(Member(script), ct);

    public async Task<string?> BringBackAsync(ScriptRow script, CancellationToken ct)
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

/// <summary>What a run from the designer or a Test run may set for itself.</summary>
/// <param name="Working">Run the working files, not the saved version.</param>
/// <param name="Settings">Setting values for this run only (a Test run's form).</param>
public sealed record ScriptRunOptions(bool Test = false, bool Working = false, JsonObject? Settings = null, JsonObject? TellReplies = null);

/// <summary>
/// Runs scripts. A run is one Node.js process in the script member's own sandbox, launched like an agent of its team
/// (<see cref="ScriptLaunch"/>), with <see cref="ScriptBus"/> answering the Yawble module.
///
/// - What starts a run: a trigger aimed at the script's member, a tell to it, an agent of its team, or the person.
/// - One run per script at a time. A start while one goes is recorded as a skipped run; a folder trigger's fire is
///   queued instead, its file lists merged, and one run starts with them when the going run ends. What waits is kept,
///   so it runs at the next start when the app closed meanwhile.
/// - At most <c>limit</c> runs go at once, apart from the agents' run limit; later ones wait their turn.
/// - A run has no timeout unless its script has one; time spent waiting on an agent or on the person does not count.
/// - A trigger, tell or agent run cut off by the app closing starts again from the top at the next start, at most
///   <see cref="MaxRestarts"/> times in a row; a run from the designer does not.
/// - Three failed runs in a row open one decision; a success starts the count again.
/// </summary>
public sealed class ScriptRunner : IWorkflowMemberHost, IWorkflowMemberRuns
{
    public const int MaxRestarts = 3;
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
    private readonly Dictionary<long, Live> _running = [];                                  // by script
    private readonly Dictionary<long, List<WorkflowFolderQueue.Entry>> _queued = [];         // by script
    private readonly ConcurrentDictionary<long, Task> _background = new();                  // by run
    private readonly LinkedList<TaskCompletionSource> _waitingForSlot = new();
    private int _slotsInUse;

    /// <param name="limit">How many script runs may go at once (the global policy's value, read at each start).</param>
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

    public IWorkflowDecisions? Decisions { get; set; }

    /// <summary>The script members' clones of their teams' repositories; null: a run has no clone (its working folder is empty).</summary>
    public IScriptRepos? Repos { get; set; }

    /// <summary>A run's output as it arrives (run id, text).</summary>
    public event Action<long, string>? Output;

    /// <summary>A run started, or ended (run id).</summary>
    public event Action<long>? RunChanged;

    public bool IsRunning(long scriptId) { lock (_lock) return _running.ContainsKey(scriptId); }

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

    public bool IsWorkflowMember(long memberId) => _store.IsScriptMember(memberId);

    /// <summary>A trigger fired at a script's member (called inside the bus's gate: it never waits for the run).</summary>
    public TriggerFire FireWorkflow(MemberRef member, string source, JsonObject payload, bool queueWhileBusy = false)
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
    /// <param name="startedBy">"trigger:&lt;id&gt;", "tell", "agent:&lt;member&gt;", "person" or "test".</param>
    /// <param name="queueFolderChange">A folder trigger's fire: queued while a run goes, not skipped.</param>
    public ScriptStart Start(long scriptId, string startedBy, JsonNode? input, ScriptRunOptions? options = null,
        (string Source, JsonObject Payload)? queueFolderChange = null, int restarts = 0, long? restartOf = null)
    {
        options ??= new ScriptRunOptions();
        if (_store.Get(scriptId) is not { } script) return new ScriptStart(false, null, "there is no such script");
        Live live;
        long runId;
        lock (_lock)
        {
            if (_running.ContainsKey(scriptId))
            {
                if (queueFolderChange is { } change)
                {
                    var waiting = WorkflowFolderQueue.Merge(_queued.GetValueOrDefault(scriptId) ?? [], change.Source, change.Payload, _log);
                    _queued[scriptId] = waiting;
                    _store.SetFolderQueue(scriptId, WorkflowFolderQueue.ToJson(waiting)); // kept, so the app closing does not lose them
                    return new ScriptStart(false, null, null, Queued: true);
                }
                var skipped = _store.StartRun(scriptId, startedBy, input, script.SavedCommit, options.Test, options.Working,
                    status: ScriptRunStatus.Skipped, reason: AlreadyRunning);
                return new ScriptStart(false, skipped, AlreadyRunning);
            }
            if (!options.Working && script.SavedCommit is null)
            {
                var failed = _store.StartRun(scriptId, startedBy, input, null, options.Test, false, status: ScriptRunStatus.Failed, reason: NoSavedVersion);
                RunChanged?.Invoke(failed);
                return new ScriptStart(false, failed, NoSavedVersion);
            }
            runId = _store.StartRun(scriptId, startedBy, input, options.Working ? null : script.SavedCommit, options.Test, options.Working, restarts);
            live = new Live(runId, _clock, CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token));
            _running[scriptId] = live;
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
            var restartable = !run.Test && !run.Working && (run.StartedBy == "tell" || run.StartedBy.StartsWith("trigger:", StringComparison.Ordinal)
                || run.StartedBy.StartsWith("agent:", StringComparison.Ordinal));
            if (!restartable)
            {
                _store.EndRun(run.Id, ScriptRunStatus.Interrupted, null, "the app closed while this run was going");
                continue;
            }
            if (run.Restarts >= MaxRestarts)
            {
                _store.EndRun(run.Id, ScriptRunStatus.Failed, null, $"the app closed while this run was going, {MaxRestarts + 1} times in a row; it is not started again");
                continue;
            }
            _store.EndRun(run.Id, ScriptRunStatus.Interrupted, null, "the app closed while this run was going; it starts again from the top");
            if (Start(run.ScriptId, run.StartedBy, run.Input, restarts: run.Restarts + 1, restartOf: run.Id) is { Started: true, RunId: { } id }) started.Add(id);
        }
        // Folder fires that waited for a run when the app closed: they run now (after the run that starts again, if one does).
        foreach (var scriptId in _store.ScriptsWithFolderQueue())
        {
            var waiting = WorkflowFolderQueue.FromJson(_store.FolderQueue(scriptId));
            _store.SetFolderQueue(scriptId, null);
            foreach (var entry in waiting)
                if (Start(scriptId, entry.Source, TriggerInput(entry.Payload()), queueFolderChange: (entry.Source, entry.Payload())) is { Started: true, RunId: { } id })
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

    private async Task ExecuteAsync(ScriptRow script, long runId, string startedBy, JsonNode? input, ScriptRunOptions options, Live live, long? restartOf)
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
            if (options.Test) _store.SavedClearTest(script.Id);
            await _folders.ExportAsync(script.TeamId, script.Key, options.Working ? null : script.SavedCommit, export, live.Token);
            if (Repos is { } clones) await clones.PrepareAsync(script, live.Token);
            prepared = true;
            var manifest = ScriptManifest.Parse(File.ReadAllText(Path.Combine(export, ScriptManifest.File)));
            // What started the run must be a kind script.json accepts. The person's own Run and Test run always may.
            if (StartKind(startedBy, input) is { } kind && !manifest.Triggers.Contains(kind))
                throw new ScriptProblem($"{script.Name} does not accept a start by {kind}: its script.json accepts {string.Join(", ", manifest.Triggers)}");
            var settings = manifest.Effective(Merged(_store.Settings(script.MemberId), options.Settings));
            var context = new ScriptRunContext(runId, script, input, settings, options.Test, options.TellReplies, restartOf);
            launch = new ScriptLaunch(export, manifest.Main, _node, bytes => OnOutput(live, bytes));
            live.Launch = launch;
            var bus = new ScriptBus(context, _store, Calls, live, live.Token);
            using var timeout = WatchTimeout(script, live);
            var outcome = await _launcher.RunAsync(new LaunchRequest(script.Team, script.Member, RunKind.Headless, "script", null, Probe: launch, Tools: bus), live.Token);
            exitCode = outcome.Exit?.ExitCode;
            (string Status, string? Reason) ended = live.Ended is { } asked
                ? (asked, AskedReason(asked, script))
                : outcome.End switch
                {
                    RunEnd.Completed => (ScriptRunStatus.Succeeded, null),
                    RunEnd.Stopped => (ScriptRunStatus.Stopped, "stopped"),
                    RunEnd.Interrupted => (ScriptRunStatus.Interrupted, outcome.Reason),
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
        catch (OperationCanceledException) { status = live.Ended ?? ScriptRunStatus.Stopped; reason = AskedReason(status, script); }
        catch (ScriptProblem e) { reason = e.Message; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Teams.GitException or InvalidOperationException or ArgumentException)
        {
            reason = "the run could not be prepared: " + e.Message;
        }
        finally
        {
            launch?.CleanUp();
            try { if (Directory.Exists(export)) Directory.Delete(export, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            FlushLog(live, final: true);
            // The app is closing: the run stays recorded as going, and the next start records it as interrupted and,
            // for a trigger, tell or agent run, starts it again.
            leftGoing = _stopping.IsCancellationRequested && status == ScriptRunStatus.Interrupted;
            if (!leftGoing) _store.EndRun(runId, status, exitCode, reason);
            if (haveSlot) ReleaseSlot();
            List<WorkflowFolderQueue.Entry>? queued;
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
    /// folder, event). Null for a start that list does not govern (the person's Run or Test run, the Concierge's).
    /// </summary>
    public static string? StartKind(string startedBy, JsonNode? input)
    {
        if (startedBy == "tell") return "tell";
        if (startedBy.StartsWith("agent:", StringComparison.Ordinal)) return "agent";
        if (!startedBy.StartsWith("trigger:", StringComparison.Ordinal)) return null;
        var kind = (input as JsonObject)?["kind"] is JsonValue v && v.TryGetValue<string>(out var k) ? k : null;
        return kind is not null && ScriptManifest.TriggerKinds.Contains(kind) ? kind : null;
    }

    /// <summary>Why a run the runner itself ended (Stop, its timeout) ended.</summary>
    private static string AskedReason(string status, ScriptRow script) =>
        status == ScriptRunStatus.TimedOut ? $"it passed its timeout of {script.TimeoutMin} min" : "stopped";

    private static JsonObject Merged(JsonObject stored, JsonObject? forThisRun)
    {
        var all = (JsonObject)stored.DeepClone();
        foreach (var (name, value) in forThisRun ?? []) all[name] = value?.DeepClone();
        return all;
    }

    /// <summary>Three failed runs in a row open one decision; a success closes the count.</summary>
    private async Task AfterRunAsync(ScriptRow script, string status)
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
        lock (_lock)
        {
            if (_slotsInUse < Math.Max(1, _limit())) { _slotsInUse++; return true; }
            turn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waitingForSlot.AddLast(turn);
        }
        OnText(live, "waiting for a script slot\n");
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
            if (_waitingForSlot.First is { } next)
            {
                _waitingForSlot.RemoveFirst();
                next.Value.TrySetResult(); // the slot passes to the next run
            }
            else _slotsInUse--;
        }
    }

    // ------------------------------------------------------------------ output and the timeout

    private void OnOutput(Live live, ReadOnlyMemory<byte> bytes)
    {
        string text;
        lock (live.Decoder)
        {
            var chars = new char[live.Decoder.GetCharCount(bytes.Span, flush: false)];
            var n = live.Decoder.GetChars(bytes.Span, chars, flush: false);
            text = new string(chars, 0, n);
        }
        OnText(live, text);
    }

    private void OnText(Live live, string text)
    {
        if (text.Length == 0) return;
        lock (live.Pending)
        {
            live.Pending.Append(text);
            live.Tail.Append(text);
            if (live.Tail.Length > 8192) live.Tail.Remove(0, live.Tail.Length - 4096);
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
        lock (live.Decoder) _store.AppendLog(live.RunId, text);
        return true;
    }

    /// <summary>The last line of the run's output that reads like an error ("main.js:14 TypeError: ..."), else its last line.</summary>
    private static string? LastErrorLine(Live live)
    {
        string[] lines;
        lock (live.Pending) lines = live.Tail.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var error = lines.LastOrDefault(l => l.Contains("Error", StringComparison.Ordinal) && !l.StartsWith("at ", StringComparison.Ordinal));
        var line = error ?? lines.LastOrDefault(l => !l.StartsWith("at ", StringComparison.Ordinal) && !l.StartsWith("Node.js v", StringComparison.Ordinal));
        return line is { Length: > 300 } ? line[..300] : line;
    }

    /// <summary>Ends the run as timed out once the time it spent not waiting passes its script's timeout; null when the script has none.</summary>
    private IDisposable? WatchTimeout(ScriptRow script, Live live)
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
    private sealed class Live(long runId, TimeProvider clock, CancellationTokenSource cancel) : IScriptWaits, IDisposable
    {
        private readonly DateTimeOffset _began = clock.GetUtcNow();
        private readonly Lock _waitLock = new();
        private TimeSpan _waited;
        private int _waiting;
        private DateTimeOffset _waitBegan;

        public long RunId => runId;
        public CancellationToken Token => cancel.Token;
        public ScriptLaunch? Launch { get; set; }
        public Decoder Decoder { get; } = Encoding.UTF8.GetDecoder();
        public StringBuilder Pending { get; } = new();
        public StringBuilder Tail { get; } = new();
        public int FlushScheduled;

        /// <summary>Set when the person stopped it or it timed out: what its status is to be.</summary>
        public string? Ended { get; private set; }

        public void End(string status, IScriptLauncher launcher)
        {
            Ended ??= status;
            // A launch that reached its sandbox is stopped there; one still being prepared is cancelled.
            if (Launch?.RunKey is not { } key || !launcher.Stop(key)) cancel.Cancel();
        }

        /// <summary>The time the run has gone, without the time it spent waiting.</summary>
        public TimeSpan Worked()
        {
            lock (_waitLock)
            {
                var now = clock.GetUtcNow();
                return now - _began - _waited - (_waiting > 0 ? now - _waitBegan : TimeSpan.Zero);
            }
        }

        public IDisposable Waiting()
        {
            lock (_waitLock)
            {
                if (_waiting++ == 0) _waitBegan = clock.GetUtcNow();
            }
            return new Wait(this);
        }

        private void Resumed()
        {
            lock (_waitLock)
            {
                if (--_waiting == 0) _waited += clock.GetUtcNow() - _waitBegan;
            }
        }

        public void Dispose() => cancel.Dispose();

        private sealed class Wait(Live owner) : IDisposable
        {
            private int _done;
            public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) owner.Resumed(); }
        }
    }
}

/// <summary>
/// The bus's two seams for members that are not agents, routed by what the member is: a workflow member to the workflow
/// runner, a script's member to the script runner.
/// </summary>
public sealed class MemberHosts(Func<IWorkflowMemberHost?> workflows, Func<IWorkflowMemberHost?> scripts) : IWorkflowMemberHost
{
    private IWorkflowMemberHost? For(long memberId) =>
        scripts() is { } s && s.IsWorkflowMember(memberId) ? s : workflows() is { } w && w.IsWorkflowMember(memberId) ? w : null;

    public bool IsWorkflowMember(long memberId) => For(memberId) is not null;

    public TriggerFire FireWorkflow(MemberRef member, string source, JsonObject payload, bool queueWhileBusy = false) =>
        For(member.Id)?.FireWorkflow(member, source, payload, queueWhileBusy) ?? new TriggerFire("skipped", null, "the member runs nothing");
}

/// <summary><see cref="MemberHosts"/> for the bus's runner: a tell to a workflow member or to a script's member.</summary>
public sealed class MemberRuns(Func<IWorkflowMemberRuns?> workflows, Func<IWorkflowMemberRuns?> scripts) : IWorkflowMemberRuns
{
    private IWorkflowMemberRuns? For(long memberId) =>
        scripts() is { } s && s.IsWorkflowMember(memberId) ? s : workflows() is { } w && w.IsWorkflowMember(memberId) ? w : null;

    public bool IsWorkflowMember(long memberId) => For(memberId) is not null;

    public Task<RunResult> RunForBusAsync(RunContext run, CancellationToken ct) =>
        For(run.Member.Id)?.RunForBusAsync(run, ct) ?? Task.FromResult(RunResult.Fail("the member runs nothing"));
}

/// <summary>The failure decision as a bus decision card from the script's member (Needs you), outside any run.</summary>
public sealed class BusScriptDecisions(BusEngine bus) : IWorkflowDecisions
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
