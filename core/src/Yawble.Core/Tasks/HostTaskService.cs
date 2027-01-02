using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Integrations;
using Yawble.Core.Provenance;
using Yawble.Core.Teams;

namespace Yawble.Core.Tasks;

/// <summary>A team repository as a task sees it: where the person's checkout is and which branch is the base.</summary>
public sealed record TaskRepoInfo(string Path, string BaseBranch);

/// <summary>What the definition resolves to right now (the Tasks tab's live panel, and what Save checks).</summary>
public sealed record TaskPreview(string? ProgramResolved, string? Commit, PinSet? Pins, TaskRefusal? Refusal);

/// <summary>
/// What turning Always allow on for an entry covers: <see cref="Lines"/> in the person's words, and the same parts as
/// data. <see cref="Key"/> is confirmed back; a secret is its variable, its Connection's name and its field, never a value.
/// </summary>
public sealed record AlwaysCover(string Key, IReadOnlyList<string> Lines, string Command, string? Commit, IReadOnlyList<string> Scripts, IReadOnlyList<string> Files,
    IReadOnlyList<(string Variable, string Connection, string Field)> Secrets)
{
    /// <summary>The entry's parameters: Always allow covers every value of each that passes its check.</summary>
    public IReadOnlyList<TaskParam> Params { get; init; } = [];
}

/// <summary>Everything computed fresh from the checkout for one request, ask or run.</summary>
public sealed record TaskEvaluation(HostTask Task, TaskRepoInfo Repo, RepoGit Git, string Commit, string ProgramResolved, string? ProgramRelative, string Workdir,
    string DefinitionJson, string DefinitionHash, PinSet Pins, string FilesHash, string WorkdirPath)
{
    /// <summary>True when it runs in a repository: the base branch and clean checkout rule applies. False: it runs in a folder of the team outside every repository.</summary>
    public bool InRepo { get; init; } = true;

    /// <summary>
    /// Whether a standing approval still covers what would run: the definition, the pinned files (or the commit). Every
    /// secret's place is part of the definition hash (<see cref="TaskPinning.SecretPlaces"/>), so a moved place asks again.
    /// </summary>
    public bool Covers(ApprovalRow? a) =>
        a is not null && a.DefinitionHash == DefinitionHash
        && (Task.Def.PinMode == PinModes.Commit ? a.CommitSha == Commit : a.FilesHash == FilesHash);

    /// <summary>What Always allow is given for when it is turned on now: the same parts <see cref="Covers"/> compares.</summary>
    public string CoverKey => DefinitionHash + ":" + (Task.Def.PinMode == PinModes.Commit ? Commit : FilesHash);
}

/// <summary>
/// Host tasks, the core: the programs a team may have run on this computer, outside any sandbox, only under the
/// person's approval tied to what will execute. An entry is set up by the person, or made by a request of the Concierge
/// or the team's Manager (<see cref="RequestProgramAsync"/>: a program, its arguments, where, and why), which allows
/// nothing until the person answers it. An agent, a script or the Concierge asks for an entry to run by its name
/// (<see cref="RequestAsync"/>) and can supply nothing else. A program that runs in a repository runs on the base
/// branch of the person's own checkout, only when it is clean. Results reach the asker as a wake-up through
/// <c>wake</c>. This class has no UI and no tool surface: <see cref="HostTaskRpc"/> wires those.
/// </summary>
public sealed class HostTaskService
{
    /// <summary>
    /// How long one second of a task's time limit lasts: one second. A test that waits for a time limit shortens it, so
    /// the 10-second minimum does not cost 10 real seconds; the limit saved, shown and reported stays in seconds.
    /// </summary>
    internal TimeSpan SecondLength { get; set; } = TimeSpan.FromSeconds(1);

    public const int DeclineCooldownMinutes = 10, MaxAsksPerTeamPerHour = 10, KeepLogsPerTask = 20;

    /// <summary>The note of an ask closed because what would run changed while it waited: a fresh ask of the same requester replaces it.</summary>
    public const string ReplacedNote = "stale: the code or the definition changed while the request waited";

    private readonly HostTaskStore _store;
    private readonly HostGit _git;
    private readonly Func<long, string, TaskRepoInfo?> _repoOf;
    private readonly Func<long, string> _docsRootOf;
    private readonly Func<TaskWake, Task> _wake;
    private readonly TimeProvider _clock;
    private readonly Func<string, string?> _readEnv;
    private readonly Action<string>? _log;
    private readonly Func<long, string?>? _teamKeyOf;
    private readonly Connections.ConnectionService? _connections;
    private readonly object _gate = new();
    /// <summary>Each key a run holds (its task, its checkout) and the runs holding it, with their task (guarded by <see cref="_gate"/>).</summary>
    private readonly Dictionary<string, List<(long Run, long Task)>> _busy = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, (CancellationTokenSource Cts, Task Done)> _active = new();
    /// <summary>The log file of each run under way (its record names the log only once it is over).</summary>
    private readonly ConcurrentDictionary<long, string> _liveLogs = new();
    /// <summary>The report events of each run that is going (removed once its report is stored).</summary>
    private readonly ConcurrentDictionary<long, HostRunCollector> _collectors = new();

    /// <param name="repoOf">The team's repository by name ("main" is the primary), or null when the team has none by that name.</param>
    /// <param name="docsRootOf">The team's documents folder, where full logs go (under task-runs/).</param>
    /// <param name="wake">Delivers a message to the requesting agent (a PersonTell on its deliverable).</param>
    /// <param name="readEnv">The person's environment (for the named pass-through variables); tests substitute it.</param>
    /// <param name="teamKeyOf">The team's key (null or empty when it has none), which names a run's log file.</param>
    /// <param name="connections">Where the variables a task takes from a Connection are checked (at save) and read (at each start).</param>
    public HostTaskService(string connectionString, HostGit git, Func<long, string, TaskRepoInfo?> repoOf, Func<long, string> docsRootOf, Func<TaskWake, Task> wake,
        TimeProvider? clock = null, Func<string, string?>? readEnv = null, Action<string>? log = null, Connections.ConnectionService? connections = null,
        Func<long, string?>? teamKeyOf = null, string? appDataRoot = null)
    {
        _teamKeyOf = teamKeyOf;
        _connections = connections;
        _clock = clock ?? TimeProvider.System;
        _store = new HostTaskStore(connectionString, _clock, appDataRoot);
        _git = git;
        _repoOf = repoOf;
        _docsRootOf = docsRootOf;
        _wake = wake;
        _readEnv = readEnv ?? Environment.GetEnvironmentVariable;
        _log = log;
    }

    public HostTaskStore Store => _store;

    /// <summary>
    /// Whether a request is answered with an earlier run that passed on identical inputs instead of starting a run. On by default;
    /// a test of the approval and queue flows turns it off so that asking again means a run again.
    /// </summary>
    public bool ReuseEarlierPasses { get; set; } = true;

    /// <summary>
    /// Where the person's own entry runs when it names neither a repository nor a folder ("No repository", no folder
    /// chosen): the team's documents folder. Any other entry is returned as it is.
    /// </summary>
    public HostTaskDef Placed(long teamId, HostTaskDef def)
    {
        if (def.Folder is not null || !string.IsNullOrWhiteSpace(def.Repo)) return def;
        string docs;
        try { docs = Path.GetFullPath(_docsRootOf(teamId)); }
        catch (InvalidOperationException) { throw new ArgumentException("no such team"); }
        return def with { Repo = "", Workdir = ".", Folder = docs };
    }

    /// <summary>Where the app keeps the az.cmd it puts first on a program's PATH (<see cref="TaskProcess.PutUtf8AzureCliFirst"/>). Null: none.</summary>
    public string? ShimDir { get; set; }

    /// <summary>The names of a team's repositories ("main" first). Null: only "main".</summary>
    public Func<long, IReadOnlyList<string>>? RepoNamesOf { get; set; }

    /// <summary>
    /// A team's folders outside its repositories where a program may be run: its documents folder and the folders on its
    /// list (the team's settings). Null: none.
    /// </summary>
    public Func<long, IReadOnlyList<string>>? TeamFoldersOf { get; set; }

    /// <summary>
    /// What is installed on this computer, for a program that waits for a dependency (<see cref="ProgramWaiting"/>): asked
    /// each time such a program is asked to run. Tests give a fake.
    /// </summary>
    public IDependencyProbe Probe { get; set; } = new DependencyProbe();

    /// <summary>
    /// What a program still waits for on this computer, checked now through <see cref="Probe"/> and recorded (the list shows
    /// it): "waiting: ..." or null. Null too for a program with no recorded needs. Its approval is kept either way.
    /// </summary>
    public string? WaitingFor(HostTask task)
    {
        if (_store.Needs(task.Id) is not { } need) return null;
        var waiting = ProgramWaiting.Text(ProgramWaiting.Missing(need, Probe));
        _store.SetWaiting(task.Id, waiting);
        return waiting;
    }

    private static string WaitingRefusal(string waiting) =>
        $"{waiting}. The program keeps its approval and runs once this is on the computer; nothing else is needed. Say what is missing in your report.";

    /// <summary>
    /// The pin of a program's standing approval, to carry it with the team to another computer: what it covers now, or the
    /// pin it was carried here with while that has not matched yet. Null: no standing approval, or it no longer covers what would run.
    /// </summary>
    public async Task<CarriedPin?> CarriedPinAsync(HostTask task, CancellationToken ct = default)
    {
        var approval = _store.Approval(task.Id);
        if (approval is null) return null;
        if (approval.Carried is { } carried) return carried;
        var (eval, _) = await EvaluateAsync(task, strict: false, ct);
        return eval is not null && eval.Covers(approval) ? ApprovalPin.Of(eval, Environment.MachineName) : null;
    }

    /// <summary>
    /// Whether the standing approval covers what would run. A carried one is checked against its pin
    /// (<see cref="ApprovalPin.Check"/>): when it matches it becomes this computer's own approval (and covers), otherwise
    /// the reasons are returned and the person is asked again.
    /// </summary>
    private (bool Covers, ApprovalRow? Approval, IReadOnlyList<string> PinReasons, string? From) Cover(TaskEvaluation eval)
    {
        var approval = _store.Approval(eval.Task.Id);
        if (approval?.Carried is not { } carried) return (eval.Covers(approval), approval, [], null);
        var reasons = ApprovalPin.Check(carried, eval);
        if (reasons.Count > 0) return (false, approval, reasons, carried.From);
        _store.RebindCarried(eval.Task.Id, eval.DefinitionHash, eval.FilesHash, eval.DefinitionJson, TaskPinning.FilesJson(eval.Pins.Files), eval.Commit);
        approval = _store.Approval(eval.Task.Id);
        return (eval.Covers(approval), approval, [], null);
    }

    /// <summary>"approved on X, but here: a; b" for an approval carried from another computer that does not match here.</summary>
    private static string PinText(IReadOnlyList<string> reasons, string? from) =>
        $"the approval carried from {(string.IsNullOrEmpty(from) ? "another computer" : from)} does not cover it here: {string.Join("; ", reasons)}";

    /// <summary>The Connections bindings are checked against and read from (null: none on this host).</summary>
    public Connections.ConnectionService? Connections => _connections;

    /// <summary>Overridable for tests: the log cap and the grace after a kill.</summary>
    public long LogCapBytes { get; set; } = 50L * 1024 * 1024;

    /// <summary>
    /// On app start: a run left 'running' means the app died; the job object killed its process (returns how many). A run
    /// left 'queued' never started: it ends 'not-run' ("the app restarted before it could start"), and
    /// <see cref="WakeLeftQueuedAsync"/> tells each asker. The queue is not resumed: nothing starts on its own at start-up.
    /// </summary>
    public int Recover()
    {
        _store.DeleteUnansweredLeftOver();
        var cut = _store.RunningRunRows();
        var interrupted = _store.MarkInterrupted();
        _leftInterrupted = [.. cut.Select(r => _store.Run(r.Id) ?? r)];
        var left = new List<TaskRunRow>();
        foreach (var run in _store.QueuedRuns())
            if (_store.EndQueued(run.Id, "not-run", RestartedReason) && _store.Run(run.Id) is { } ended)
            {
                left.Add(ended);
                if (ended.TaskId is { } taskId && _store.TaskById(taskId) is { } task) _store.Call(task, ended.RequestedBy, ended.Deliverable, "cancelled", RestartedReason, ended, null);
            }
        _leftQueued = left;
        return interrupted;
    }

    private static Actor Who => Actor.Current ?? Actor.Window;

    // ------------------------------------------------------------------ the person's definitions

    /// <summary>Resolves a definition against the checkout without requiring it to be clean: what Save checks and the live panel shows.</summary>
    public async Task<TaskPreview> PreviewAsync(long teamId, HostTaskDef def, CancellationToken ct = default)
    {
        var (eval, refusal) = await EvaluateAsync(new HostTask(0, teamId, def, "", null), strict: false, ct);
        return new TaskPreview(eval?.ProgramResolved, eval?.Commit, eval?.Pins, refusal);
    }

    /// <summary>Saves a definition (new, or replacing the same name's, which deletes its approval). Refuses with the reason.</summary>
    public async Task<HostTask> SaveAsync(long teamId, HostTaskDef def, CancellationToken ct = default)
    {
        HostTaskRules.Validate(def);
        def = HostTaskRules.ValidateBindings(def, _connections);
        // A task with commands only for other systems saves as it is: this computer has nothing to resolve, and the task says "not set up" when asked to run.
        if (def.ForOs(HostOs.Current) is null) return _store.Save(teamId, def, Who.User);
        var (eval, refusal) = await EvaluateAsync(new HostTask(0, teamId, def, "", null), strict: false, ct);
        if (refusal is not null) throw new ArgumentException(refusal.Message);
        // Nothing but the command line to pin (no script, no package files, no extra files): the entry says so itself.
        if (def.PinMode == PinModes.Files && eval!.Pins.CommandLineOnly) def = def with { CommandLineOnly = true };
        return _store.Save(teamId, def, Who.User);
    }

    /// <summary>What <see cref="RebindConnection"/> did: the programs it changed (by name) and whether any program of the team reads such a Connection at all.</summary>
    public sealed record RebindResult(IReadOnlyList<string> Changed, bool AnyRead);

    /// <summary>
    /// Binds the open bindings (<see cref="EnvBinding.IsOpen"/>: no Connection chosen yet) of the team's programs whose Connection name satisfies
    /// <paramref name="reads"/> to the Connection <paramref name="targetId"/>, through the check a by-hand edit goes through
    /// (<see cref="HostTaskRules.ValidateBindings"/>: the Connection and the field must be there), and saves each as an edit: a standing "Always
    /// allow" that no longer covers the program is revoked, so it asks again. Only those bindings are changed and checked: another binding of the
    /// program, open or not, stays as it is, and a binding that already has a Connection (linked, or set by hand) is never moved by name. Nothing is
    /// changed unless every program passes. Refuses (ArgumentException) with the reason.
    /// </summary>
    public RebindResult RebindConnection(long teamId, Func<string, bool> reads, long targetId)
    {
        var changed = new List<(HostTask Task, HostTaskDef Def)>();
        var anyRead = false;
        foreach (var task in _store.Tasks(teamId))
        {
            if (task.Def.EnvFromConnections.Any(b => reads(b.ConnectionName))) anyRead = true;
            var open = task.Def.EnvFromConnections.Where(b => b.IsOpen && reads(b.ConnectionName)).Select(b => b.Name).ToHashSet(StringComparer.Ordinal);
            if (open.Count == 0) continue;
            var def = task.Def with
            {
                EnvFromConnections = [.. task.Def.EnvFromConnections.Select(b => open.Contains(b.Name)
                    ? b with { ConnectionId = targetId.ToString(System.Globalization.CultureInfo.InvariantCulture) } : b)],
            };
            def = HostTaskRules.ValidateBindings(def, _connections, b => open.Contains(b.Name));
            changed.Add((task, def));
        }
        foreach (var (task, def) in changed) _store.Save(teamId, def, Who.User);
        return new RebindResult([.. changed.Select(c => c.Task.Def.Name)], anyRead);
    }

    public void Delete(long teamId, string name)
    {
        var task = _store.Task(teamId, name) ?? throw new ArgumentException($"no task named '{name}'");
        _store.Delete(task.Id);
    }

    public void RevokeApproval(long teamId, string name) =>
        _store.RevokeApproval((_store.Task(teamId, name) ?? throw new ArgumentException($"no task named '{name}'")).Id);

    /// <summary>asks | always | always-but-changed (the last when the standing approval no longer matches the base commit).</summary>
    public async Task<string> ApprovalStateAsync(HostTask task, CancellationToken ct = default)
    {
        var approval = _store.Approval(task.Id);
        if (approval is null) return "asks";
        var (eval, _) = await EvaluateAsync(task, strict: false, ct);
        if (eval is null) return "always";
        // A carried approval is shown as covering when its pin matches here; it becomes this computer's own at its next run.
        if (approval.Carried is { } carried) return ApprovalPin.Check(carried, eval).Count == 0 ? "always" : "always-but-changed";
        return eval.Covers(approval) ? "always" : "always-but-changed";
    }

    // ------------------------------------------------------------------ the Always allow switch

    /// <summary>
    /// What turning Always allow on for an entry would cover now, in the person's words: the command, where it runs, the
    /// script and its commit, the extra files, and each secret's place. <see cref="AlwaysCover.Key"/> is what the person
    /// confirms; the entry is turned on only while it still matches (<see cref="AlwaysAllowAsync"/>).
    /// </summary>
    public async Task<AlwaysCover> AlwaysCoverAsync(long teamId, string name, CancellationToken ct = default)
    {
        var task = AllowedTask(teamId, name);
        var (eval, refusal) = await EvaluateAsync(task, strict: false, ct);
        if (refusal is not null) throw new ArgumentException($"Always allow cannot be turned on: {refusal.Message}");
        return CoverOf(eval!);
    }

    /// <summary>
    /// The switch turned on: stores Always allow for the team at what <paramref name="shownKey"/> showed, without a run,
    /// recorded as an Always allow answer on a request is (who, how and when). When what would run changed since it was
    /// shown, nothing is stored and the new cover is returned to be shown again.
    /// </summary>
    public async Task<(bool On, AlwaysCover Cover)> AlwaysAllowAsync(long teamId, string name, string shownKey, CancellationToken ct = default)
    {
        var task = AllowedTask(teamId, name);
        var who = Who;
        var (eval, refusal) = await EvaluateAsync(task, strict: false, ct);
        if (refusal is not null) throw new ArgumentException($"Always allow cannot be turned on: {refusal.Message}");
        var cover = CoverOf(eval!);
        if (!string.Equals(cover.Key, shownKey, StringComparison.Ordinal)) return (false, cover);
        _store.MarkAllowed(task.Id, here: who.Via == Actor.App);
        _store.SetApproval(task.Id, eval!.DefinitionHash, eval.FilesHash, eval.DefinitionJson, TaskPinning.FilesJson(eval.Pins.Files), eval.Commit, who);
        return (true, cover);
    }

    /// <summary>The switch turned off: the entry stays on the list and asks before each run (Ask me each time).</summary>
    public void AlwaysOff(long teamId, string name) => RevokeApproval(teamId, name);

    private HostTask AllowedTask(long teamId, string name)
    {
        var task = _store.Task(teamId, name) ?? throw new ArgumentException($"no task named '{name}'");
        if (!task.Allowed) throw new ArgumentException("this program waits for your answer to its request: answer the request first");
        return task;
    }

    private static AlwaysCover CoverOf(TaskEvaluation eval)
    {
        var def = eval.Task.Def;
        var commit = TaskPinning.Short(eval.Commit);
        List<string> scripts = eval.InRepo
            ? [.. eval.Pins.Files.Where(f => !Path.IsPathFullyQualified(f.Path) && IsNamed(eval, f.Path)).Select(f => f.Path)]
            : [];
        var outside = eval.Pins.Files.Where(f => Path.IsPathFullyQualified(f.Path)).Select(f => f.Path).ToList();
        var extra = eval.Pins.Files.Select(f => f.Path).Where(p => !scripts.Contains(p) && !outside.Contains(p)).ToList();
        var lines = new List<string> { $"The command: {HostTaskRpc.CommandLine(def)}" };
        lines.Add(eval.InRepo
            ? $"Where: the repository {def.Repo}{(def.Workdir is { Length: > 0 } w && w != "." ? $", folder {w}" : "")}, on {eval.Repo.BaseBranch} at commit {commit}"
            : $"Where: {def.Folder}");
        lines.AddRange(scripts.Select(s => $"The script: {s} as it is at commit {commit}"));
        lines.AddRange(outside.Select(p => $"The file: {p} as it is now"));
        if (extra.Count > 0) lines.Add($"Extra files: {string.Join(", ", extra)}{(eval.InRepo ? $" as they are at commit {commit}" : "")}");
        lines.AddRange(def.EnvFromConnections.Select(b => $"A secret: {b.Name} from the field {b.Field} of your Connection '{b.ConnectionName}'"));
        lines.AddRange(def.Params.Select(p => $"Any value of {p.Name} that passes its check, run after run without asking: {p.Accepts}"));
        lines.Add((def.PinMode == PinModes.Commit
            ? $"Any new commit on {eval.Repo.BaseBranch}, or a change to any of these, asks you again. Replacing a value inside a Connection does not."
            : "A change to any of these asks you again. Replacing a value inside a Connection does not.")
            + (def.Params.Count > 0 ? " Changing a parameter (its name, kind, range or choices) asks you again too." : ""));
        return new AlwaysCover(eval.CoverKey, lines, HostTaskRpc.CommandLine(def), eval.InRepo ? eval.Commit : null, scripts, [.. outside, .. extra],
            [.. def.EnvFromConnections.Select(b => (b.Name, b.ConnectionName, b.Field))]) { Params = def.Params };
    }

    // ------------------------------------------------------------------ the agent's request

    /// <summary>
    /// <c>task_run(name, reason)</c>: refused (a precondition, said in terms of what the person must fix), already waiting, asked, or
    /// started on a standing approval. Returns at once; the outcome of a run arrives as a wake-up.
    /// </summary>
    /// <param name="mayAsk">False for an asker that may not put a request before the person (a member that is not the
    /// Manager): the entry runs when "always" covers it, and is refused otherwise.</param>
    /// <param name="askerKind">Who asks, for the request's card: "manager", "member", "concierge", "companion" or "script"; null: read from the requester's key.</param>
    /// <param name="values">The values for the task's parameters, by name. A missing, extra or failing value is refused in one
    /// sentence before anything is asked or run (<see cref="TaskParams.FillAsync"/>).</param>
    /// <param name="runAnyway">True: the run never joins a run of the same task and values, nor folds into a run of a newer commit
    /// (the caller checks that only the person or a Manager asks for it). It also starts a real run when an earlier run passed on identical inputs.</param>
    /// <param name="reuse">False for a caller that needs the run itself (a script waiting for its output, the release check): an earlier
    /// pass on identical inputs is not answered for it.</param>
    public async Task<TaskRequestResult> RequestAsync(long teamId, string name, string reason, string member, long deliverable, long causationSeq, CancellationToken ct = default,
        bool mayAsk = true, string? askerKind = null, IReadOnlyDictionary<string, string>? values = null, bool runAnyway = false, bool reuse = true)
    {
        var task = _store.Task(teamId, name?.Trim() ?? "");
        if (task is null)
        {
            var names = _store.Tasks(teamId).Select(t => t.Def.Name).ToList();
            return new TaskRequestResult(RequestKind.Refused, $"refused: there is no task named '{name}'. Tasks: {(names.Count == 0 ? "none" : string.Join(", ", names))}.", Precondition: 1);
        }
        if (string.IsNullOrWhiteSpace(reason)) throw new ArgumentException("give a reason (one line) for running the task");

        if (_store.LastDecline(task.Id) is { } d
            && DateTimeOffset.TryParse(d.At, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            && _clock.GetUtcNow() - at < TimeSpan.FromMinutes(DeclineCooldownMinutes))
        {
            _store.Call(task, member, deliverable, "deny", "declined recently", null, Actor.Current);
            return Refused(task, 0, $"the person declined this task a moment ago{(string.IsNullOrWhiteSpace(d.Note) ? "" : $": {d.Note.Trim()}")}. "
                + $"Do not ask again for {DeclineCooldownMinutes} minutes; carry on without it or say what you need in your report.");
        }

        // A program waiting for a dependency here refuses with what is missing, checked again now: once it is there, this passes.
        if (WaitingFor(task) is { } waitingFor)
        {
            _store.Call(task, member, deliverable, "deny", "waiting for a dependency", null, Actor.Current);
            return Refused(task, ProgramWaiting.Precondition, WaitingRefusal(waitingFor));
        }

        var (eval, refusal) = await EvaluateAsync(task, strict: true, ct);
        if (refusal is not null)
        {
            _store.Call(task, member, deliverable, "deny", $"precondition {refusal.Precondition}", null, Actor.Current);
            return Refused(task, refusal.Precondition, refusal.Message);
        }

        // The values are checked before anything else: a missing, extra or failing one runs nothing and asks nothing.
        var (fill, badValues) = await FillAsync(eval!, values, ct);
        if (badValues is not null)
        {
            _store.Call(task, member, deliverable, "deny", "values", null, Actor.Current);
            return Refused(task, ValuesPrecondition, badValues);
        }

        // A busy task or checkout refuses nothing: a new ask is made as usual, and an allowed run waits its turn.

        // A request that already waits is answered first: repeating it must not add a refused run each time.
        if (_store.PendingAsk(task.Id) is { } waiting)
            return new TaskRequestResult(RequestKind.AlreadyWaiting, $"asked: task {task.Def.Name} already waits for the person (request {waiting.Id}). Do not ask again.", waiting.Id);

        if (BindingRefusal(eval!, null, member, deliverable, Actor.Current, fill) is { } unbound) return Refused(task, 9, unbound);

        // A run of this program on the same files, command and values passed, or failed and reported tests: nothing starts and the person is not asked.
        if (reuse && ReuseEarlierPasses && !runAnyway && await ReusableAsync(eval!, fill!, ct) is { } passed)
        {
            var text = ReusedText(passed);
            _store.Call(task, member, deliverable, "allow", $"reused run {passed.Id}", null, Actor.Current);
            // The request leaves its own row (reused, nothing ran); the answer still names the run that really passed.
            _store.InsertReused(task, passed, member, deliverable > 0 ? deliverable : null, causationSeq > 0 ? causationSeq : null, Actor.Current);
            return new TaskRequestResult(RequestKind.Reused, text, RunId: passed.Id) { Message = text };
        }

        // A deliverable that already had the program run as often as its cap allows: only the person's yes starts another run.
        if (CapReached(task, deliverable) is { } capNote)
        {
            if (!mayAsk)
            {
                _store.Call(task, member, deliverable, "deny", "run cap", null, Actor.Current);
                return Refused(task, 0, $"{capNote} {MemberMayNotAsk}");
            }
            var capAsk = await CreateAskAsync(task, eval!, fill!, _store.Approval(task.Id), member, $"{reason} ({capNote})", deliverable, causationSeq, ct, askerKind, runAnyway, capNote);
            _store.Call(task, member, deliverable, "asked", "run cap", null, Actor.Current);
            return new TaskRequestResult(RequestKind.Asked,
                $"asked: {capNote} The person decides (request {capAsk}); only their yes starts another run, runAnyway does not. You will be woken with the answer in this deliverable. Do other work or end your turn; do not ask again.", capAsk);
        }

        if (eval is null) throw new InvalidOperationException("no evaluation without a refusal");
        var (covers, approval, pinReasons, carriedFrom) = Cover(eval);
        if (covers)
        {
            var (reservation, runId, ahead, covered) = await PlaceAsync(eval, fill!, null, member, deliverable, causationSeq, "allow", Actor.Current, runAnyway, ct);
            if (covered is not null)
            {
                _store.Call(task, member, deliverable, "queued", covered, _store.Run(runId), Actor.Current);
                return new TaskRequestResult(RequestKind.Queued,
                    $"{Capital(covered)} (standing approval): run {runId} of task {task.Def.Name}{fill!.Shown} waits for it and gets its result. You will be woken with the result.",
                    RunId: runId) { Message = covered, Covered = covered };
            }
            if (reservation is null)
            {
                var message = WaitsText(ahead, TaskNameOfRun(ahead));
                _store.Call(task, member, deliverable, "queued", $"waits for run {ahead}", _store.Run(runId), Actor.Current);
                return new TaskRequestResult(RequestKind.Queued,
                    $"{message} (standing approval). Run {runId} of task {task.Def.Name}{fill!.Shown} starts by itself when it is its turn. You will be woken when it starts and with the result.",
                    RunId: runId) { Message = message };
            }
            var behind = await StartRunAsync(reservation, runId, eval, fill!, null, member, deliverable, causationSeq, "allow", Actor.Current, ct);
            return new TaskRequestResult(RequestKind.Started,
                $"started: run {runId} of task {task.Def.Name}{At(eval.Commit)}{fill!.Shown} (standing approval). You will be woken with the result.{Line(behind)}", RunId: runId);
        }

        // An approval carried from another computer that does not match here: the reason goes with the refusal or the ask.
        var pinText = pinReasons.Count > 0 ? PinText(pinReasons, carriedFrom) : null;

        if (!mayAsk)
        {
            _store.Call(task, member, deliverable, "deny", "only the Manager asks", null, Actor.Current);
            return Refused(task, 0, pinText is null ? MemberMayNotAsk : $"{pinText}. {Capital(MemberMayNotAsk)}");
        }

        if (AskLimitText(teamId, askerKind, member) is { } limited)
        {
            _store.Call(task, member, deliverable, "deny", "too many requests", null, Actor.Current);
            return Refused(task, 0, limited);
        }
        var askId = await CreateAskAsync(task, eval, fill!, approval, member, reason, deliverable, causationSeq, ct, askerKind, runAnyway);
        _store.Call(task, member, deliverable, "asked", pinText is null ? null : "carried approval differs here", null, Actor.Current);
        return new TaskRequestResult(RequestKind.Asked,
            $"asked: task {task.Def.Name}{fill!.Shown} waits for the person (request {askId}){(pinText is null ? "" : $": {pinText}")}. "
            + "You will be woken with the result in this deliverable. Do other work or end your turn; do not ask again.", askId);
    }

    /// <summary>
    /// "program X already ran N times in this deliverable (the cap is N)" when the program has a cap and the deliverable has executed that
    /// many runs of it already (reused rows, refused and not-run requests are not counted); null: no cap, none reached, or no deliverable.
    /// </summary>
    private string? CapReached(HostTask task, long deliverable)
    {
        if (task.Def.MaxRunsPerDeliverable is not { } cap || deliverable <= 0) return null;
        var count = _store.ExecutedRuns(task.TeamId, task.Def.Name, deliverable);
        return count >= cap
            ? $"program {task.Def.Name} already ran {count} time{(count == 1 ? "" : "s")} in this deliverable and its cap is {cap} run{(cap == 1 ? "" : "s")} per deliverable."
            : null;
    }

    /// <summary>Where the person can add a program themselves, as the refusal says it.</summary>
    public const string AddYourselfRoute = "Settings > Integrations > Programs agents may run > Add a program yourself";

    /// <summary>True for an asker that is a paired companion (or MCP client): the person told it to ask, so the guard does not apply.</summary>
    private static bool IsCompanion(string? askerKind, string member) =>
        string.Equals(askerKind, "companion", StringComparison.Ordinal) || member.StartsWith("_companion", StringComparison.Ordinal);

    /// <summary>
    /// The refusal for a team that already has <see cref="MaxAsksPerTeamPerHour"/> asks waiting for the person within the last
    /// hour, or null. Says the limit, when the next ask can be made (the person answers one, or the oldest is an hour old) and
    /// that the person can add the program themselves. Asks the person answered are not counted: the guard stops a flood of
    /// open asks, not a team the person is answering.
    /// </summary>
    private string? AskLimitText(long teamId, string? askerKind, string member)
    {
        if (IsCompanion(askerKind, member)) return null;
        var now = _clock.GetUtcNow();
        var waiting = _store.WaitingAsks(teamId, now.AddHours(-1));
        if (waiting.Count < MaxAsksPerTeamPerHour) return null;
        var when = "when the person answers one of them";
        if (DateTimeOffset.TryParse(waiting[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var oldest))
        {
            var minutes = Math.Max(1, (int)Math.Ceiling((oldest.AddHours(1) - now).TotalMinutes));
            when += $", or in {minutes} minute{(minutes == 1 ? "" : "s")} at the latest";
        }
        return $"this team already has {waiting.Count} requests waiting for the person (the limit is {MaxAsksPerTeamPerHour} waiting at once in the last hour). "
            + $"You can ask again {when}. Say what you need in your report instead; the person can also add the program themselves: {AddYourselfRoute}.";
    }

    /// <summary>The precondition number of a refusal for a run's values (missing, extra or failing a check).</summary>
    public const int ValuesPrecondition = 10;

    /// <summary>A run's values checked against the task's parameters, in the task's own repository (<see cref="TaskParams.FillAsync"/>).</summary>
    private Task<(ParamFill? Fill, string? Refusal)> FillAsync(TaskEvaluation eval, IReadOnlyDictionary<string, string>? values, CancellationToken ct) =>
        TaskParams.FillAsync(eval.Task.Def, values, eval.InRepo ? eval.Git : null, _store.TeamName(eval.Task.TeamId), ct);

    /// <summary>What a member that is not its team's Manager is told when the program it wants would have to be put before the person.</summary>
    public const string MemberMayNotAsk = "only your team's Manager may ask the person to run a program on their computer. "
        + "Ask your Manager: say which program, its arguments, the folder it runs in and why.";

    private static string At(string? commit) => string.IsNullOrEmpty(commit) ? "" : $" at {TaskPinning.Short(commit)}";

    /// <summary>A warning put on a line of its own after a start message, or nothing.</summary>
    private static string Line(string? warning) => warning is null ? "" : "\n" + warning;

    /// <summary>
    /// The warning that the checkout's HEAD is behind origin's base branch, as of the last fetch (this fetches nothing), or null:
    /// up to date, a program outside every repository, no origin or no remote-tracking ref, or any git error. Never stops a run.
    /// </summary>
    internal static async Task<string?> BehindOriginAsync(TaskEvaluation eval, CancellationToken ct)
    {
        if (!eval.InRepo || string.IsNullOrWhiteSpace(eval.Repo.BaseBranch)) return null;
        try
        {
            var r = await eval.Git.TryAsync(ct, "rev-list", "--count", "HEAD..refs/remotes/origin/" + eval.Repo.BaseBranch);
            if (r.ExitCode != 0 || !int.TryParse(r.Stdout.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n <= 0) return null;
            return BehindText(n, eval.Repo.BaseBranch);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>The line a start message and a result carry when the checkout is behind origin.</summary>
    public static string BehindText(int commits, string baseBranch) =>
        $"The checkout is {commits} commit(s) behind origin/{baseBranch}: run git_checkout_update first to build current code.";

    // ------------------------------------------------------------------ a request for a program the person has not allowed yet

    /// <summary>
    /// <c>program_request</c>: the Concierge or a team's Manager asks to have a program run. A command the team's list
    /// already holds (the same program, arguments, place and secret) is asked for by its entry, so "always" runs it at
    /// once. Anything else makes an entry that allows nothing, and a request the person answers: Allow once, Always allow
    /// for this team, or Don't allow (which removes the entry). Refused before it reaches the person: a shell line, a
    /// place that is not the team's, a program or folder that is not there, a repository that is not on its base branch
    /// with a clean checkout, a secret that cannot be read, and a command the person declined a moment ago.
    /// </summary>
    public async Task<TaskRequestResult> RequestProgramAsync(long teamId, ProgramRequest request, string requester, string askerKind, long deliverable, long causationSeq,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Reason))
            throw new ArgumentException("give a reason: one sentence in plain words on why this program needs to run (the person reads it on the request)");
        if (string.IsNullOrWhiteSpace(request.Program)) throw new ArgumentException("which program? Give its name or its full path");
        var def = DefinitionOf(teamId, request);
        HostTaskRules.Validate(def);
        def = HostTaskRules.ValidateBindings(def, _connections);

        var listed = _store.Tasks(teamId).Where(t => SameCommand(t.Def, def)).OrderByDescending(t => t.Allowed).FirstOrDefault();
        if (listed is not null)
            return await RequestAsync(teamId, listed.Def.Name, request.Reason, requester, deliverable, causationSeq, ct, askerKind: askerKind, values: request.Values);

        def = def with { Name = FreeName(teamId, request.Name, def) };
        var probe = new HostTask(0, teamId, def, "", null) { Origin = TaskOrigins.Request, AskedBy = requester, Reason = request.Reason, Allowed = false, Confirmed = false };
        var (eval, refusal) = await EvaluateAsync(probe, strict: true, ct);
        if (refusal is not null) return new TaskRequestResult(RequestKind.Refused, $"refused: {refusal.Message}", Precondition: refusal.Precondition);
        // Values that fail refuse the request before an entry is made: nothing is listed, asked or run.
        if ((await FillAsync(eval!, request.Values, ct)).Refusal is { } badValues)
            return new TaskRequestResult(RequestKind.Refused, $"refused: {badValues}", Precondition: ValuesPrecondition);
        if (_store.LastDeclineOf(teamId, eval!.DefinitionHash) is { } d
            && DateTimeOffset.TryParse(d.At, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            && _clock.GetUtcNow() - at < TimeSpan.FromMinutes(DeclineCooldownMinutes))
            return new TaskRequestResult(RequestKind.Refused, $"refused: the person did not allow this program a moment ago{(string.IsNullOrWhiteSpace(d.Note) ? "" : $": {d.Note.Trim()}")}. "
                + $"Do not ask again for {DeclineCooldownMinutes} minutes; carry on without it or say what you need.", Precondition: 0);
        if (AskLimitText(teamId, askerKind, requester) is { } limited)
            return new TaskRequestResult(RequestKind.Refused, "refused: " + limited, Precondition: 0);

        var entry = _store.Save(teamId, def, null, (requester, request.Reason.Trim()));
        TaskRequestResult result;
        try
        {
            result = await RequestAsync(teamId, entry.Def.Name, request.Reason, requester, deliverable, causationSeq, ct, askerKind: askerKind, values: request.Values);
        }
        catch
        {
            DropIfNeverAllowed(entry.Id);
            throw;
        }
        if (result.Kind == RequestKind.Refused) DropIfNeverAllowed(entry.Id);
        return result;
    }

    /// <summary>Removes an entry a request made when the person never allowed it and no request waits for it: nothing stays allowed, nothing stays listed.</summary>
    private void DropIfNeverAllowed(long taskId)
    {
        if (_store.TaskById(taskId) is { Allowed: false } entry && _store.PendingAsk(entry.Id) is null) _store.Delete(entry.Id);
    }

    /// <summary>
    /// What a <c>program_request</c> would ask for, checked as a request is and with nothing made, asked or run: its
    /// definition, and the entry of the team's list it would run as (<see cref="RequestProgramAsync"/>), if one holds the command.
    /// </summary>
    public (HostTaskDef Def, HostTask? Listed) PlannedProgram(long teamId, ProgramRequest request)
    {
        var def = DefinitionOf(teamId, request);
        HostTaskRules.Validate(def);
        def = HostTaskRules.ValidateBindings(def, _connections);
        var listed = _store.Tasks(teamId).Where(t => SameCommand(t.Def, def)).OrderByDescending(t => t.Allowed).FirstOrDefault();
        return (def with { Name = listed?.Def.Name ?? request.Name?.Trim() ?? "" }, listed);
    }

    /// <summary>Why a program could not run later with these values: no command for this system, no such repository, or a value that fails. Null: nothing known now.</summary>
    public async Task<string?> PlannedRefusalAsync(long teamId, HostTaskDef def, IReadOnlyDictionary<string, string> values, CancellationToken ct = default)
    {
        if (def.ForOs(HostOs.Current) is not { } here) return HostOs.NotSetUp(HostOs.Current);
        RepoGit? git = null;
        if (here.Folder is null)
        {
            if (_repoOf(teamId, here.Repo) is not { } repo) return $"the repository '{here.Repo}' is not a repository of this team on this computer.";
            git = new RepoGit(_git, repo.Path);
        }
        return (await TaskParams.FillAsync(here, values, git, _store.TeamName(teamId), ct)).Refusal;
    }

    /// <summary>The entry a request describes: the place resolved to a repository of the team or one of its folders, and the secret to a Connection.</summary>
    private HostTaskDef DefinitionOf(long teamId, ProgramRequest r)
    {
        var folder = string.IsNullOrWhiteSpace(r.Folder) ? null : r.Folder.Trim();
        var repo = string.IsNullOrWhiteSpace(r.Repo) ? null : r.Repo.Trim();
        var workdir = ".";
        string? teamFolder = null;
        if (folder is not null && Path.IsPathFullyQualified(folder))
        {
            if (repo is not null) throw new ArgumentException("give a repository and a folder inside it, or the full path of one of the team's folders, not both");
            var full = Path.GetFullPath(folder);
            if (RepoHolding(teamId, full) is { } held)
            {
                repo = held.Name;
                var relative = Path.GetRelativePath(held.Info.Path, full).Replace('\\', '/');
                workdir = relative.Length == 0 ? "." : relative;
            }
            else
            {
                repo = "";
                teamFolder = full;
            }
        }
        else
        {
            repo ??= "main";
            workdir = folder ?? ".";
        }
        var bindings = new List<EnvBinding>();
        if (r.Secret is { } secret)
        {
            if (_connections is null) throw new ArgumentException("Connections are not available on this computer, so no secret can come from one");
            var wanted = secret.Connection.Trim();
            var connection = _connections.List().FirstOrDefault(c => string.Equals(c.Name, wanted, StringComparison.OrdinalIgnoreCase)
                    || c.Id.ToString(CultureInfo.InvariantCulture) == wanted)
                ?? throw new ArgumentException($"there is no Connection named '{wanted}' (the person adds one in Settings > Integrations > Connections)");
            bindings.Add(new EnvBinding(secret.Env.Trim(), connection.Id.ToString(CultureInfo.InvariantCulture), secret.Field.Trim(), connection.Name));
        }
        return new HostTaskDef("x", repo, r.Program.Trim(), [.. r.Args], workdir, r.TimeoutSeconds ?? 600, [], [], PinModes.Files, CommandLineOnly: true)
        {
            EnvFromConnections = bindings, Folder = teamFolder, Params = [.. r.Params], Inputs = [.. r.Inputs], ReusePassedOf = [.. r.ReusePassedOf], MaxRunsPerDeliverable = r.MaxRunsPerDeliverable,
            UsualDurationSec = r.UsualDurationSec, ResultsFile = r.ResultsFile, PrintsProgress = r.PrintsProgress, ExitCodes = r.ExitCodes,
        };
    }

    /// <summary>The same program, arguments, parameters, place and secrets (the name, the time limit and the notes aside).</summary>
    private static bool SameCommand(HostTaskDef a, HostTaskDef b)
    {
        static string Dir(string w) => w.Replace('\\', '/').Trim('/') is { Length: > 0 } d && d != "." ? d : "";
        var paths = TrackedTree.PathComparison;
        return string.Equals(a.Program.Trim(), b.Program.Trim(), paths) && a.Args.SequenceEqual(b.Args, StringComparer.Ordinal)
            && JsonNode.DeepEquals(TaskParams.Json(a.Params), TaskParams.Json(b.Params))
            && string.Equals(a.Folder ?? "", b.Folder ?? "", paths)
            && (a.Folder is not null || (string.Equals(a.Repo, b.Repo, StringComparison.OrdinalIgnoreCase) && string.Equals(Dir(a.Workdir), Dir(b.Workdir), paths)))
            && !TaskPinning.SecretPlaceChanged(a, b);
    }

    /// <summary>The entry's name: the asked one when it is free, else one made from the program and its first plain argument, numbered when taken.</summary>
    private string FreeName(long teamId, string? asked, HostTaskDef def)
    {
        static string Word(string text) => new string([.. Path.GetFileNameWithoutExtension(text.Replace('\\', '/').Split('/')[^1]).ToLowerInvariant()
            .Select(ch => ch is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '.' or '_' or '-' ? ch : '-')]).Trim('-', '.', '_');
        string name;
        if (!string.IsNullOrWhiteSpace(asked))
        {
            name = asked.Trim().ToLowerInvariant();
            HostTaskRules.Validate(def with { Name = name });
            if (_store.Task(teamId, name) is not null)
                throw new ArgumentException($"'{name}' is already the name of another program this team may run; leave the name out or choose another");
            return name;
        }
        var first = def.Args.FirstOrDefault(a => a.Length > 0 && !a.StartsWith('-') && !a.StartsWith('/'));
        name = Word(def.Program);
        if (first is not null && Word(first) is { Length: > 0 } second) name = name.Length == 0 ? second : $"{name}-{second}";
        if (name.Length == 0) name = "program";
        if (name.Length > 32) name = name[..32].TrimEnd('-', '.', '_');
        var free = name;
        for (var n = 2; _store.Task(teamId, free) is not null; n++) free = $"{name}-{n}";
        return free;
    }

    private static TaskRequestResult Refused(HostTask task, int precondition, string message) =>
        new(RequestKind.Refused, $"refused: task {task.Def.Name}: {message}", Precondition: precondition);

    /// <summary>
    /// Makes the request the person answers. Its detail shows the arguments as they will run (each parameter's place filled
    /// with its checked value), <c>paramArgs</c> (the index in <c>args</c> of each parameter's argument, in the order of
    /// <c>params</c>), <c>params</c> and the <c>values</c> passed, which an approval runs with.
    /// </summary>
    private async Task<long> CreateAskAsync(HostTask task, TaskEvaluation eval, ParamFill fill, ApprovalRow? approval, string member, string reason, long deliverable, long causation,
        CancellationToken ct, string? askerKind = null, bool runAnyway = false, string? capNote = null)
    {
        // An approval carried from another computer that does not match here: each reason is shown on the request.
        var carriedFrom = approval?.Carried?.From;
        var carried = approval?.Carried is { } pin && ApprovalPin.Check(pin, eval) is { Count: > 0 } reasons ? reasons : null;
        var detail = new JsonObject
        {
            // The run cap this request waits on (only the person's yes starts the run).
            ["cap"] = capNote,
            // Run anyway: once allowed, the run joins no other run and folds into none.
            ["runAnyway"] = runAnyway ? true : null,
            ["commit"] = eval.Commit, ["program"] = eval.ProgramResolved, ["workdir"] = eval.WorkdirPath, ["args"] = new JsonArray(fill.Args.Select(a => (JsonNode?)a).ToArray()),
            ["paramArgs"] = new JsonArray(fill.Indexes.Select(i => (JsonNode?)i).ToArray()), ["params"] = TaskParams.Json(task.Def.Params),
            ["values"] = fill.Passed.Count == 0 ? null : fill.ValuesObject(),
            ["timeout_s"] = task.Def.TimeoutSeconds, ["env_names"] = new JsonArray(task.Def.EnvNames.Select(a => (JsonNode?)a).ToArray()), ["pin_mode"] = task.Def.PinMode,
            ["env_from_connections"] = new JsonArray(task.Def.EnvFromConnections.Select(b => (JsonNode?)b.Shown).ToArray()),
            ["pinned"] = new JsonArray(eval.Pins.Files.Select(f => (JsonNode?)f.Path).ToArray()),
            ["warnings"] = new JsonArray([.. (carried is null ? Array.Empty<string>() : new[] { $"Asked again on this computer: {PinText(carried, carriedFrom)}." }).Concat(eval.Pins.Warnings).Select(w => (JsonNode?)w)]),
            ["carried"] = carried is null ? null : new JsonObject
            {
                ["from"] = carriedFrom, ["reasons"] = new JsonArray([.. carried.Select(r => (JsonNode?)r)]),
            },
            ["standingApproval"] = approval is not null,
            // What the request's card says in plain words: who asks, where it runs, which script of the repository, which secrets.
            ["asker"] = askerKind, ["origin"] = task.Origin,
            // Whether the person set it up or allowed it on the computer (an agent asked for it otherwise).
            ["confirmed"] = task.Confirmed,
            ["place"] = eval.InRepo ? "repo" : "folder",
            ["repo"] = eval.InRepo ? task.Def.Repo : null, ["branch"] = eval.InRepo ? eval.Repo.BaseBranch : null,
            ["scripts"] = new JsonArray(eval.InRepo ? [.. eval.Pins.Files.Where(f => !Path.IsPathFullyQualified(f.Path) && IsNamed(eval, f.Path)).Select(f => (JsonNode?)f.Path)] : []),
            ["secrets"] = new JsonArray(task.Def.EnvFromConnections.Select(b => (JsonNode?)new JsonObject { ["env"] = b.Name, ["connection"] = b.ConnectionName, ["field"] = b.Field }).ToArray()),
            // What the program is, for the person's approval: the files it reads and the descriptive fields (each left out when not set).
            ["inputs"] = task.Def.Inputs.Count > 0 ? new JsonArray(task.Def.Inputs.Select(i => (JsonNode?)i).ToArray()) : null,
            ["usualDurationSec"] = task.Def.UsualDurationSec, ["resultsFile"] = task.Def.ResultsFile,
            ["printsProgress"] = task.Def.PrintsProgress, ["exitCodes"] = task.Def.ExitCodes,
        };
        // A carried approval's definition is the portable one of another computer: its reasons above say what differs.
        if (approval is not null && approval.CarriedJson is null)
            detail["changed"] = await TaskPinning.DescribeChangeAsync(approval, eval.DefinitionJson, eval.Pins, eval.Commit, eval.DefinitionHash, eval.FilesHash, task.Def.PinMode,
                eval.InRepo ? eval.Git : null, ct);
        return _store.InsertAsk(task, member, reason, deliverable, causation, eval.Commit, eval.DefinitionHash, eval.FilesHash, detail.ToJsonString());
    }

    /// <summary>Whether a pinned file of the repository is one the command itself names: its program or one of its arguments.</summary>
    private static bool IsNamed(TaskEvaluation eval, string path) =>
        string.Equals(path, eval.ProgramRelative, TrackedTree.PathComparison)
        || eval.Task.Def.Args.Any(a => string.Equals(TaskPinning.Resolve(eval.Workdir, a), path, TrackedTree.PathComparison));

    /// <summary>Who asked, as the waiting request's card says it (null: read from the requester's key).</summary>
    private static string? AskerKindOf(TaskAskRow ask)
    {
        if (ask.DetailJson is null) return null;
        try { return JsonNode.Parse(ask.DetailJson)?["asker"]?.GetValue<string>(); }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException) { return null; }
    }

    // ------------------------------------------------------------------ the person's decision

    /// <summary>
    /// Approves a waiting ask: "Allow once", or with <paramref name="always"/> "Always allow for this team" (pinned at the hashes shown).
    /// Everything is recomputed first: if the base commit, either hash or the checkout differs from what the ask showed, nothing
    /// runs, the ask is closed as stale and a fresh one (with the new diff) replaces it.
    /// </summary>
    public async Task<TaskRequestResult> ApproveAsync(long askId, bool always, CancellationToken ct = default)
    {
        var ask = _store.Ask(askId);
        if (ask is null || ask.State != "pending") throw new ArgumentException($"request {askId} is not waiting");
        var who = Who;
        var task = _store.TaskById(ask.TaskId);
        if (task is null)
        {
            _store.CloseAsk(askId, "declined", "stale: the task was deleted", who);
            await WakeAsync(ask, $"The person approved request {askId}, but task {ask.TaskName} no longer exists; nothing ran.");
            return new TaskRequestResult(RequestKind.Refused, "refused: the task no longer exists", Precondition: 1);
        }

        var (eval, refusal) = await EvaluateAsync(task, strict: true, ct);
        if (refusal is not null)
        {
            _store.CloseAsk(askId, "declined", $"stale: {refusal.Message}", who);
            DropIfNeverAllowed(task.Id);
            await WakeAsync(ask, $"The person approved request {askId} for task {task.Def.Name}, but it could not run and nothing ran: {refusal.Message}");
            return Refused(task, refusal.Precondition, refusal.Message);
        }

        // The values the request showed are checked again (a commit still resolves in the repository) and run as shown.
        var (fill, badValues) = await FillAsync(eval!, ValuesOf(ask), ct);
        if (badValues is not null)
        {
            _store.CloseAsk(askId, "declined", $"stale: {badValues}", who);
            DropIfNeverAllowed(task.Id);
            await WakeAsync(ask, $"The person approved request {askId} for task {task.Def.Name}, but its values no longer pass and nothing ran: {badValues}");
            return Refused(task, ValuesPrecondition, badValues);
        }

        if (eval!.Commit != ask.CommitSha || eval.DefinitionHash != ask.DefinitionHash || eval.FilesHash != ask.FilesHash)
        {
            _store.CloseAsk(askId, "declined", ReplacedNote, who);
            var fresh = await CreateAskAsync(task, eval, fill!, _store.Approval(task.Id), ask.Member, ask.Reason, ask.Deliverable, ask.CausationSeq, ct, AskerKindOf(ask),
                RunAnywayOf(ask), CapNoteOf(ask));
            await WakeAsync(ask, $"Request {askId} for task {task.Def.Name} went stale (the base branch or the task changed before the person decided), so nothing ran. "
                + $"A fresh request {fresh}, showing what changed, waits for the person.");
            return new TaskRequestResult(RequestKind.Asked,
                $"stale: the base branch or the task changed since the request was shown; nothing ran. A fresh request {fresh} waits.", fresh);
        }

        if (BindingRefusal(eval, askId, ask.Member, ask.Deliverable, who, fill) is { } unbound)
        {
            _store.CloseAsk(askId, "declined", $"stale: {unbound}", who);
            DropIfNeverAllowed(task.Id);
            await WakeAsync(ask, $"The person approved request {askId} for task {task.Def.Name}, but {unbound}");
            return Refused(task, 9, unbound);
        }

        // The answer is recorded whatever is running: a busy task or checkout only makes the run wait its turn.
        if (!_store.CloseAsk(askId, "approved", null, who)) throw new ArgumentException($"request {askId} is not waiting");
        _store.MarkAllowed(task.Id, here: who.Via == Actor.App);
        if (always) _store.SetApproval(task.Id, eval.DefinitionHash, eval.FilesHash, eval.DefinitionJson, TaskPinning.FilesJson(eval.Pins.Files), eval.Commit, who);
        var (reservation, runId, ahead, covered) = await PlaceAsync(eval, fill!, askId, ask.Member, ask.Deliverable, ask.CausationSeq, "approved", who, RunAnywayOf(ask), ct);
        if (covered is not null)
        {
            _store.Call(task, ask.Member, ask.Deliverable, "queued", covered, _store.Run(runId), who);
            await WakeAsync(new TaskWake(ask.TeamId, ask.Member, ask.Deliverable, ask.CausationSeq,
                $"{Capital(covered)}.\nThe person allowed request {askId}{(always ? " (Always for this team)" : "")}. Run {runId} of task {task.Def.Name}{fill!.Shown} waits for it and gets its result; "
                + "you will be woken with the result.") { Progress = true });
            var said = $"Allowed: {covered}";
            return new TaskRequestResult(RequestKind.Queued, said, askId, runId) { Message = said, Covered = covered };
        }
        if (reservation is null)
        {
            var message = WaitsText(ahead, TaskNameOfRun(ahead));
            _store.Call(task, ask.Member, ask.Deliverable, "queued", $"waits for run {ahead}", _store.Run(runId), who);
            await WakeAsync(new TaskWake(ask.TeamId, ask.Member, ask.Deliverable, ask.CausationSeq,
                $"{message}\nThe person allowed request {askId}{(always ? " (Always for this team)" : "")}. Run {runId} of task {task.Def.Name}{fill!.Shown} starts by itself when it is its turn; "
                + "you will be woken when it starts and with the result.") { Progress = true });
            return new TaskRequestResult(RequestKind.Queued, message, askId, runId) { Message = message };
        }
        var behind = await StartRunAsync(reservation, runId, eval, fill!, askId, ask.Member, ask.Deliverable, ask.CausationSeq, "approved", who, ct);
        return new TaskRequestResult(RequestKind.Started, $"started: run {runId} of task {task.Def.Name}{fill!.Shown}{(always ? " (Always for this team stored)" : "")}{Line(behind)}", askId, runId);
    }

    /// <summary>The run cap a waiting request waits on (its detail's "cap"); null when it is not a cap request.</summary>
    private static string? CapNoteOf(TaskAskRow ask)
    {
        if (ask.DetailJson is null) return null;
        try { return JsonNode.Parse(ask.DetailJson)?["cap"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null; }
        catch (System.Text.Json.JsonException) { return null; }
    }

    /// <summary>Whether a waiting request asked to run anyway (its detail's "runAnyway").</summary>
    private static bool RunAnywayOf(TaskAskRow ask)
    {
        if (ask.DetailJson is null) return false;
        try { return JsonNode.Parse(ask.DetailJson)?["runAnyway"] is JsonValue v && v.TryGetValue<bool>(out var b) && b; }
        catch (System.Text.Json.JsonException) { return false; }
    }

    /// <summary>The values a waiting request showed (its detail's "values"); null when it has none.</summary>
    private static Dictionary<string, string>? ValuesOf(TaskAskRow ask)
    {
        if (ask.DetailJson is null) return null;
        try { return TaskParams.ParseValues(JsonNode.Parse(ask.DetailJson)?["values"]); }
        catch (Exception e) when (e is System.Text.Json.JsonException or ArgumentException or InvalidOperationException) { return null; }
    }

    public async Task DeclineAsync(long askId, string? note, CancellationToken ct = default)
    {
        var ask = _store.Ask(askId);
        if (ask is null || ask.State != "pending") throw new ArgumentException($"request {askId} is not waiting");
        var who = Who;
        _store.CloseAsk(askId, "declined", string.IsNullOrWhiteSpace(note) ? null : note.Trim(), who);
        if (_store.TaskById(ask.TaskId) is { } task)
        {
            _store.Call(task, ask.Member, ask.Deliverable, "declined", null, null, who);
            DropIfNeverAllowed(task.Id); // a request the person does not allow leaves nothing allowed and nothing listed
        }
        await WakeAsync(new TaskWake(ask.TeamId, ask.Member, ask.Deliverable, ask.CausationSeq, (CapNoteOf(ask) is { } cap ? $"The person declined to run task {ask.TaskName} again (request {askId}): {cap} Nothing ran." : $"The person declined your request to run task {ask.TaskName} (request {askId})")
            + (string.IsNullOrWhiteSpace(note) ? "." : $": {note.Trim()}") + " Do not try another way; carry on without it or say what you need.") { Declined = true });
    }

    /// <summary>
    /// Withdraws a waiting ask whose requester no longer waits for it (a script run that ended): closed like a stale one
    /// (so it is no decline and starts no pause), noted in the call log, and nobody is woken. False when it no longer waited.
    /// </summary>
    public bool WithdrawAsk(long askId, string why)
    {
        var ask = _store.Ask(askId);
        if (ask is null || ask.State != "pending") return false;
        if (!_store.CloseAsk(askId, "declined", $"stale: withdrawn, {why}", null)) return false;
        if (_store.TaskById(ask.TaskId) is { } task)
        {
            _store.Call(task, ask.Member, ask.Deliverable, "cancelled", why, null, null);
            DropIfNeverAllowed(task.Id);
        }
        return true;
    }

    /// <summary>The person runs their own task from the Tasks tab: same preconditions and records, no ask, no agent to wake.</summary>
    /// <param name="values">The values for the task's parameters, checked as an agent's are.</param>
    /// <param name="runAnyway">True: it never joins a run of the same task and values, nor folds into a run of a newer commit.</param>
    public async Task<TaskRequestResult> RunNowAsync(long teamId, string name, CancellationToken ct = default, IReadOnlyDictionary<string, string>? values = null,
        bool runAnyway = false)
    {
        var task = _store.Task(teamId, name) ?? throw new ArgumentException($"no task named '{name}'");
        // An entry a request made runs only once the person answered that request.
        if (!task.Allowed) throw new ArgumentException("this program waits for your answer to its request: answer the request first");
        if (WaitingFor(task) is { } waitingFor)
            return Refused(task, ProgramWaiting.Precondition, $"{waitingFor}. It runs once this is on the computer.");
        var (eval, refusal) = await EvaluateAsync(task, strict: true, ct);
        if (refusal is not null) return Refused(task, refusal.Precondition, refusal.Message);
        var (fill, badValues) = await FillAsync(eval!, values, ct);
        if (badValues is not null) return Refused(task, ValuesPrecondition, badValues);
        if (BindingRefusal(eval!, null, null, 0, Who, fill) is { } unbound) return Refused(task, 9, unbound);
        var (reservation, runId, ahead, covered) = await PlaceAsync(eval!, fill!, null, null, 0, 0, "allow", Who, runAnyway, ct);
        if (covered is not null)
        {
            _store.Call(task, null, 0, "queued", covered, _store.Run(runId), Who);
            var said = $"{Capital(covered)}: run {runId} waits for it and gets its result";
            return new TaskRequestResult(RequestKind.Queued, said, RunId: runId) { Message = said, Covered = covered };
        }
        if (reservation is null)
        {
            var message = WaitsText(ahead, TaskNameOfRun(ahead));
            _store.Call(task, null, 0, "queued", $"waits for run {ahead}", _store.Run(runId), Who);
            return new TaskRequestResult(RequestKind.Queued, message, RunId: runId) { Message = message };
        }
        var behind = await StartRunAsync(reservation, runId, eval!, fill!, null, null, 0, 0, "allow", Who, ct);
        return new TaskRequestResult(RequestKind.Started, $"started: run {runId} of task {task.Def.Name}{fill!.Shown}{Line(behind)}", RunId: runId);
    }

    /// <summary>
    /// The person stops a running task (its whole process tree is killed and the agent is told), or takes a queued one out
    /// of the queue (it ends 'not-run', "cancelled by the person").
    /// </summary>
    public bool Cancel(long runId)
    {
        if (_active.TryGetValue(runId, out var a))
        {
            a.Cts.Cancel();
            return true;
        }
        return CancelQueued(runId, CancelledByPerson);
    }

    /// <summary>How long <see cref="StopAsync"/> waits for a stopped run's record before it answers.</summary>
    internal TimeSpan StopWait { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// tasks.stop: a running run's whole process tree is killed and it is recorded 'stopped' (killed by the person), its
    /// asker woken once with the result; a queued run leaves the queue as <see cref="Cancel"/> takes it. Anything else
    /// stops nothing. Throws <see cref="ArgumentException"/> for a run that does not exist.
    /// </summary>
    public async Task<(bool Stopped, string Text)> StopAsync(long runId)
    {
        var run = _store.Run(runId) ?? throw new ArgumentException($"there is no task run {runId}");
        if (_active.TryGetValue(runId, out var a))
        {
            a.Cts.Cancel();
            // The record is written when the process tree is gone: wait for it a little, so the answer says what happened.
            var over = await Task.WhenAny(a.Done, Task.Delay(StopWait)) == a.Done;
            return (true, over
                ? $"stopped: run {runId} ({run.TaskName}) was stopped; its whole process tree was killed."
                : $"stopping: run {runId} ({run.TaskName}) is being stopped; its whole process tree is being killed.");
        }
        if (CancelQueued(runId, CancelledByPerson))
            return (true, $"cancelled: run {runId} ({run.TaskName}) was taken out of the queue and will not run.");
        var now = _store.Run(runId) ?? run;
        return (false, $"run {runId} ({now.TaskName}) is not running or queued (it is {HostTaskRunText.Outcome(now)}); nothing was stopped.");
    }

    /// <summary>How many log lines the live view shows, and how much of the log's end it reads for failures.</summary>
    public const int ViewLines = 200;
    public const int FailureScanBytes = 4 * 1024 * 1024;

    /// <summary>tasks.run: one run as the live view shows it: its state, times, the end of its log and its failures so far.</summary>
    public JsonObject View(long runId)
    {
        var run = _store.Run(runId) ?? throw new ArgumentException($"there is no task run {runId}");
        var log = LogPathOf(runId);
        var lines = ReadTail(log, ViewLines, 256 * 1024);
        var started = HostTaskRunText.ParseTime(run.StartedAt);
        var ended = HostTaskRunText.ParseTime(run.EndedAt);
        var elapsed = started is { } s ? ((ended ?? _clock.GetUtcNow()) - s).TotalMilliseconds : 0;
        return new JsonObject
        {
            ["runId"] = run.Id, ["task"] = run.TaskName, ["teamId"] = run.TeamId, ["team"] = _store.TeamName(run.TeamId),
            ["state"] = run.State, ["text"] = HostTaskRunText.Outcome(run),
            ["startedAt"] = Utc(run.StartedAt), ["endedAt"] = run.EndedAt is { } e ? Utc(e) : null,
            ["elapsedMs"] = (long)Math.Max(0, elapsed),
            ["exitCode"] = run.ExitCode, ["killedBy"] = run.KilledBy, ["timedOut"] = run.TimedOut,
            ["values"] = HostTaskRpc.ValuesNode(run.ParamValues), ["requestedBy"] = run.RequestedBy,
            ["deliverable"] = run.Deliverable is > 0 ? run.Deliverable : null, ["waitsFor"] = run.WaitsForRunId,
            ["coveredBy"] = HostTaskRpc.CoveredByJson(run), ["coverNote"] = run.CoverNote,
            ["logPath"] = log,
            ["lines"] = new JsonArray([.. (lines.Length == 0 ? [] : lines.Split('\n')).Select(l => (JsonNode?)l)]),
            ["failures"] = new JsonArray([.. HostTaskRunText.Failures(ReadTail(log, int.MaxValue, FailureScanBytes)).Select(l => (JsonNode?)l)]),
        };
    }

    /// <summary>How many past passed runs the usual running time is taken from.</summary>
    public const int UsualRuns = 10;

    /// <summary>
    /// A run is over: its events are closed and kept with it, its results file (when the program names one) is read, and the counts
    /// it records come from the file, else from the program's own result and failure lines. Never throws: a report is extra.
    /// </summary>
    private void StoreReport(long runId, HostTaskDef def, string workDir)
    {
        try
        {
            var now = _clock.GetUtcNow();
            HostRunEvents events = HostRunEvents.Empty;
            if (_collectors.TryGetValue(runId, out var collector))
            {
                collector.End(now);
                events = collector.Snapshot();
            }
            HostRunResultsFile? file = null;
            if (def.ResultsFile is { Length: > 0 } pattern
                && _store.Run(runId) is { } row && HostTaskRunText.ParseTime(row.StartedAt) is { } started
                && HostRunReports.FindResultsFile(workDir, pattern, started - TimeSpan.FromSeconds(2)) is { } found)
                file = HostRunResults.ReadFile(found);
            var (passed, failed, skipped, failing) = HostRunReports.Counts(events, file);
            _store.SetTestResults(runId, passed, failed, failing, skipped);
            _store.SetRunReport(runId, new HostRunStored(events, file).ToJson());
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            _log?.Invoke($"task run {runId}: its report was not kept: {e.Message}");
        }
    }

    /// <summary>
    /// hostTasks.runReport: the drill-in report of one run: its steps, progress, summary, result and failures as the program printed
    /// them, the counts of its results file, how long it usually takes, and the end of its log. A run that printed nothing has empty
    /// lists and null fields.
    /// </summary>
    public JsonObject RunReport(long runId)
    {
        var run = _store.Run(runId) ?? throw new ArgumentException($"there is no task run {runId}");
        var log = LogPathOf(runId);
        var stored = HostRunStored.FromJson(_store.RunReportJson(runId));
        var events = stored?.Events ?? (_collectors.TryGetValue(runId, out var collector) ? collector.Snapshot() : HostRunEvents.Empty);
        var file = stored?.ResultsFile;
        var now = _clock.GetUtcNow();
        var started = HostTaskRunText.ParseTime(run.StartedAt);
        var ended = HostTaskRunText.ParseTime(run.EndedAt);
        var elapsed = started is { } s ? ((ended ?? now) - s).TotalMilliseconds : 0;

        var steps = new JsonArray();
        foreach (var step in events.Steps)
        {
            var from = HostTaskRunText.ParseTime(step.StartedAt);
            var to = step.EndedAt is { } e ? HostTaskRunText.ParseTime(e) : null;
            steps.Add(new JsonObject
            {
                ["name"] = step.Name, ["startedAt"] = step.StartedAt, ["endedAt"] = step.EndedAt,
                ["durationMs"] = from is { } f && to is { } t ? (long)Math.Max(0, (t - f).TotalMilliseconds) : null,
            });
        }
        return new JsonObject
        {
            ["runId"] = run.Id, ["task"] = run.TaskName, ["teamId"] = run.TeamId, ["team"] = _store.TeamName(run.TeamId),
            ["state"] = run.State,
            ["startedAt"] = Utc(run.StartedAt), ["endedAt"] = run.EndedAt is { } end ? Utc(end) : null,
            ["elapsedMs"] = (long)Math.Max(0, elapsed),
            ["usualMs"] = UsualMs(run),
            ["steps"] = steps,
            ["progress"] = events.Progress is { } p ? new JsonObject { ["done"] = p.Done, ["total"] = p.Total, ["unit"] = p.Unit } : null,
            ["summary"] = events.Summary,
            ["result"] = events.Result is { } r
                ? new JsonObject { ["outcome"] = r.Passed ? "passed" : "failed", ["passed"] = r.PassedCount, ["failed"] = r.FailedCount, ["skipped"] = r.SkippedCount }
                : null,
            ["failures"] = new JsonArray([.. events.Failures.Select(x => (JsonNode?)x)]),
            ["resultsFile"] = file is null ? null : new JsonObject
            {
                ["format"] = file.Format, ["passed"] = file.Passed, ["failed"] = file.Failed, ["skipped"] = file.Skipped,
                ["failures"] = new JsonArray([.. file.Failures.Select(x => (JsonNode?)new JsonObject { ["name"] = x.Name, ["message"] = x.Message })]),
            },
            ["logTail"] = ReadTail(log, ViewLines, 256 * 1024),
        };
    }

    /// <summary>
    /// How long a run of this program usually takes: the median running time of its last <see cref="UsualRuns"/> passed runs in the team
    /// (the run itself left out), else the program's own usualDurationSec in milliseconds, else null.
    /// </summary>
    private long? UsualMs(TaskRunRow run)
    {
        var times = _store.PassedDurations(run.TeamId, run.TaskName, UsualRuns, run.Id);
        if (times.Count > 0)
        {
            var sorted = times.OrderBy(x => x).ToList();
            var mid = sorted.Count / 2;
            return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
        }
        return (run.TaskId is { } id ? _store.TaskById(id) : _store.Task(run.TeamId, run.TaskName))?.Def.UsualDurationSec is { } sec ? sec * 1000L : null;
    }

    private static string Utc(string at) => HostTaskRunText.ParseTime(at) is { } t ? t.UtcDateTime.ToString("O", CultureInfo.InvariantCulture) : at;

    /// <summary>
    /// Completes when the run is over and its record and wake-up are written (for tests and for a caller that must wait). A
    /// queued run is over once it ran to its end, was refused when its turn came, or left the queue.
    /// </summary>
    public Task WaitForRunAsync(long runId) =>
        _waiting.TryGetValue(runId, out var w) ? w.Task : _active.TryGetValue(runId, out var a) ? a.Done : Task.CompletedTask;

    /// <summary>The log of a run: the file being written while it runs, else the one its record names (null: none, or kept no longer).</summary>
    public string? LogPathOf(long runId) => _liveLogs.TryGetValue(runId, out var live) ? live : _store.Run(runId)?.LogPath;

    /// <summary>
    /// The last <paramref name="lines"/> lines of a log (at most <paramref name="maxBytes"/> from its end), read while it may still be
    /// written. The log is masked as it is written. Empty when there is no such file.
    /// </summary>
    public static string ReadTail(string? path, int lines = 40, int maxBytes = 16 * 1024)
    {
        if (path is null || !File.Exists(path)) return "";
        try
        {
            using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var start = Math.Max(0, s.Length - maxBytes);
            s.Seek(start, SeekOrigin.Begin);
            var buffer = new byte[s.Length - start];
            var read = 0;
            while (read < buffer.Length && s.Read(buffer, read, buffer.Length - read) is var got and > 0) read += got;
            var all = Encoding.UTF8.GetString(buffer, 0, read).Replace("\r\n", "\n").Split('\n');
            if (start > 0 && all.Length > 1) all = all[1..]; // the first line was cut by the byte limit
            return string.Join('\n', all.Reverse().SkipWhile(l => l.Length == 0).Take(lines).Reverse());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
    }

    // ------------------------------------------------------------------ evaluation: the preconditions, then the hashes

    /// <summary>The team's repository that holds a full path, or null.</summary>
    private (string Name, TaskRepoInfo Info)? RepoHolding(long teamId, string full)
    {
        foreach (var name in RepoNamesOf?.Invoke(teamId) ?? ["main"])
            if (_repoOf(teamId, name) is { } info && IsInside(info.Path, full)) return (name, info);
        return null;
    }

    private bool IsTeamFolder(long teamId, string full) => (TeamFoldersOf?.Invoke(teamId) ?? []).Any(f => f.Length > 0 && IsInside(f, full));

    /// <summary>
    /// The argument that names a path inside a repository of the team other than <paramref name="own"/> (null: any of
    /// them), with that repository's name; null when none does. A repository's file runs only from its own repository,
    /// where the base branch, the clean checkout and the pin of its contents apply.
    /// </summary>
    private (string Arg, string Repo)? ArgInAnotherRepo(long teamId, HostTaskDef def, string workdirPath, string? own)
    {
        foreach (var a in def.Args)
        {
            if (a.Length == 0 || a.StartsWith('-') || a.IndexOfAny(Path.GetInvalidPathChars()) >= 0) continue;
            string full;
            try { full = Path.GetFullPath(Path.Combine(workdirPath, a)); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
            if (RepoHolding(teamId, full) is { } held && !string.Equals(held.Name, own, StringComparison.OrdinalIgnoreCase) && (File.Exists(full) || Directory.Exists(full)))
                return (a, held.Name);
        }
        return null;
    }

    private async Task<(TaskEvaluation? Eval, TaskRefusal? Refusal)> EvaluateAsync(HostTask task, bool strict, CancellationToken ct)
    {
        // The command this computer runs: its own system's, else the default; with neither, nothing is set up here.
        var here = HostOs.Current;
        if (task.Def.ForOs(here) is not { } effective) return (null, new TaskRefusal(1, HostOs.NotSetUp(here)));
        task = task with { Def = effective };
        try
        {
            return task.Def.Folder is null ? await EvaluateInRepoAsync(task, strict, ct) : EvaluateInFolder(task);
        }
        catch (ArgumentException e)
        {
            return (null, new TaskRefusal(6, e.Message)); // a file the command names cannot be pinned
        }
    }

    /// <summary>A program that runs in one of the team's folders outside every repository: no commit, its files pinned by their bytes.</summary>
    private (TaskEvaluation? Eval, TaskRefusal? Refusal) EvaluateInFolder(HostTask task)
    {
        var def = task.Def;
        var folder = Path.GetFullPath(def.Folder!);
        if (!Directory.Exists(folder)) return (null, new TaskRefusal(5, $"the folder {folder} does not exist on this computer."));
        if (RepoHolding(task.TeamId, folder) is { } inRepo)
            return (null, new TaskRefusal(5, $"the folder {folder} is inside the team's repository '{inRepo.Name}': name that repository and the folder inside it."));
        if (!IsTeamFolder(task.TeamId, folder))
            return (null, new TaskRefusal(5, $"the folder {folder} is not one of this team's folders. A program runs in a repository of the team, in the team's documents folder, "
                + "or in a folder on the team's list (the team's settings, Folders)."));
        string resolved;
        string? outside = null;
        var program = def.Program.Trim();
        if (program.Contains('/') || program.Contains('\\') || Path.IsPathRooted(program))
        {
            var full = Path.GetFullPath(Path.Combine(folder, program));
            if (RepoHolding(task.TeamId, full) is { } programRepo)
                return (null, new TaskRefusal(6, $"the program {full} is a file of the team's repository '{programRepo.Name}': it runs only from that repository (name it as the place)."));
            if (!File.Exists(full)) return (null, new TaskRefusal(6, $"the program {full} is not a file on this computer."));
            resolved = outside = full;
        }
        else
        {
            var found = CliRunner.Find(program);
            if (found is null) return (null, new TaskRefusal(6, $"the program '{program}' was not found on the PATH of this computer. The person must install it, or give its full path."));
            resolved = Path.GetFullPath(found);
        }
        var pinDef = def with { Args = TaskParams.PinArgs(def) };
        if (ArgInAnotherRepo(task.TeamId, pinDef, folder, null) is { } arg)
            return (null, new TaskRefusal(6, $"the argument '{arg.Arg}' names a path in the team's repository '{arg.Repo}': a repository's files run only from that repository (name it as the place)."));
        var (defJson, defHash) = TaskPinning.Definition(task.TeamId, def, resolved);
        var pins = new PinSet(TaskPinning.OutsideFiles(outside, pinDef.Args, folder, p => RepoHolding(task.TeamId, p) is not null), []);
        var place = new TaskRepoInfo(folder, "");
        return (new TaskEvaluation(task, place, new RepoGit(_git, folder), "", resolved, null, "", defJson, defHash, pins, TaskPinning.FilesHash(pins.Files), folder) { InRepo = false }, null);
    }

    private async Task<(TaskEvaluation? Eval, TaskRefusal? Refusal)> EvaluateInRepoAsync(HostTask task, bool strict, CancellationToken ct)
    {
        var def = task.Def;
        var repo = _repoOf(task.TeamId, def.Repo);
        if (repo is null || !Directory.Exists(repo.Path))
            return (null, new TaskRefusal(2, $"the repository '{def.Repo}' is not a repository of this team on this computer."));
        var git = new RepoGit(_git, repo.Path);
        var inside = await git.TryAsync(ct, "rev-parse", "--is-inside-work-tree");
        if (inside.ExitCode != 0 || inside.Stdout != "true")
            return (null, new TaskRefusal(2, $"{repo.Path} is not a git work tree."));

        string? commit;
        if (strict)
        {
            var head = await git.TryAsync(ct, "symbolic-ref", "-q", "HEAD");
            var onBase = head.ExitCode == 0 && head.Stdout == "refs/heads/" + repo.BaseBranch;
            if (!onBase)
                return (null, new TaskRefusal(3, $"the checkout {repo.Path} is on {(head.ExitCode == 0 ? head.Stdout.Replace("refs/heads/", "") : "a detached HEAD")}, "
                    + $"not the base branch {repo.BaseBranch}. A program in a repository runs only on its base branch (code the person merged): the person must switch the checkout to it."));
            commit = await git.RevAsync("HEAD", ct);
            var status = await git.ChangesAsync(ct);
            if (status.ExitCode != 0)
                return (null, new TaskRefusal(4, $"git could not check {repo.Path}: {status.Stderr}"));
            if (status.Stdout.Length > 0)
            {
                var lines = status.Stdout.Split('\n');
                return (null, new TaskRefusal(4, $"the checkout {repo.Path} has uncommitted or untracked files ({string.Join("; ", lines.Take(5).Select(l => l.Trim()))}"
                    + (lines.Length > 5 ? $"; and {lines.Length - 5} more" : "") + "). A program in a repository runs only on a clean checkout: the person must commit, stash or remove them."));
            }
        }
        else
        {
            commit = await git.RevAsync("refs/heads/" + repo.BaseBranch, ct);
        }
        if (commit is null) return (null, new TaskRefusal(3, $"the repository {repo.Path} has no {repo.BaseBranch} branch (or no commit yet)."));

        var tree = await TrackedTree.ReadAsync(git, commit, ct);

        var workdir = def.Workdir.Replace('\\', '/').Trim('/');
        if (workdir == ".") workdir = "";
        var workdirPath = Path.GetFullPath(Path.Combine(repo.Path, workdir));
        if (!HostTaskRules.IsInsideRelative(def.Workdir) || !IsInside(repo.Path, workdirPath) || !Directory.Exists(workdirPath) || PathHasLink(repo.Path, workdirPath)
            || (workdir.Length > 0 && !tree.HasDirectory(workdir)))
            return (null, new TaskRefusal(5, $"the working folder '{def.Workdir}' is not a tracked folder inside {repo.Path} at {TaskPinning.Short(commit)} "
                + "(it is missing, outside the repository, or reached through a link)."));

        string resolved;
        string? relative = null, outside = null;
        var program = def.Program.Trim();
        if (Path.IsPathFullyQualified(program) && !IsInside(repo.Path, Path.GetFullPath(program)))
        {
            // A program given by its full path outside this repository: any program on this computer, pinned by its bytes.
            var full = Path.GetFullPath(program);
            if (RepoHolding(task.TeamId, full) is { } programRepo)
                return (null, new TaskRefusal(6, $"the program {full} is a file of the team's repository '{programRepo.Name}': it runs only from that repository (name it as the place)."));
            if (!File.Exists(full)) return (null, new TaskRefusal(6, $"the program {full} is not a file on this computer."));
            resolved = outside = full;
        }
        else if (program.Contains('/') || program.Contains('\\') || Path.IsPathRooted(program))
        {
            var full = Path.GetFullPath(Path.Combine(repo.Path, program));
            if (!IsInside(repo.Path, full) || !File.Exists(full) || PathHasLink(repo.Path, full))
                return (null, new TaskRefusal(6, $"the program '{program}' is not a regular file inside {repo.Path} (or it is reached through a link)."));
            relative = Path.GetRelativePath(repo.Path, full).Replace('\\', '/');
            if (!tree.Has(relative))
                return (null, new TaskRefusal(6, $"the program '{relative}' is not tracked at {TaskPinning.Short(commit)}: commit and merge it first, so that what runs is code the person merged."));
            resolved = full;
        }
        else
        {
            var found = CliRunner.Find(program);
            if (found is null) return (null, new TaskRefusal(6, $"the program '{program}' was not found on the PATH of this computer. The person must install it, or give its full path."));
            resolved = Path.GetFullPath(found);
        }

        // A parameter's place pins nothing; each choice of a choice parameter is pinned as an argument naming it would be.
        var pinDef = def with { Args = TaskParams.PinArgs(def) };
        if (ArgInAnotherRepo(task.TeamId, pinDef, workdirPath, def.Repo) is { } arg)
            return (null, new TaskRefusal(6, $"the argument '{arg.Arg}' names a path in the team's repository '{arg.Repo}': a repository's files run only from that repository (name it as the place)."));

        var (defJson, defHash) = TaskPinning.Definition(task.TeamId, def, resolved);
        var pins = TaskPinning.Compute(pinDef, workdir, relative, tree);
        // Also pinned: an argument that names a tracked file of this repository by its full path, and the files the
        // command names outside every repository (by their bytes).
        var more = new List<(string Path, string Blob)>(pins.Files);
        foreach (var a in pinDef.Args.Where(a => a.Length > 0 && a.IndexOfAny(Path.GetInvalidPathChars()) < 0 && Path.IsPathFullyQualified(a)))
        {
            var full = Path.GetFullPath(a);
            if (!IsInside(repo.Path, full)) continue;
            var inRepo = Path.GetRelativePath(repo.Path, full).Replace('\\', '/');
            if (tree.Files.TryGetValue(inRepo, out var blob) && !more.Any(f => string.Equals(f.Path, inRepo, TrackedTree.PathComparison))) more.Add((inRepo, blob));
        }
        more.AddRange(TaskPinning.OutsideFiles(outside, pinDef.Args, workdirPath, p => RepoHolding(task.TeamId, p) is not null || IsInside(repo.Path, p)));
        if (more.Count != pins.Files.Count) pins = pins with { Files = [.. more.OrderBy(f => f.Path, StringComparer.Ordinal)] };
        return (new TaskEvaluation(task, repo, git, commit, resolved, relative, workdir, defJson, defHash, pins, TaskPinning.FilesHash(pins.Files), workdirPath), null);
    }

    private static bool IsInside(string root, string full)
    {
        var r = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var f = Path.GetFullPath(full).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return f.StartsWith(r, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    /// <summary>
    /// True when any folder or file from <paramref name="root"/> (exclusive) down to <paramref name="full"/> is a link or junction
    /// (PathLinks' rule: a cloud, deduplicated or compressed file is plain, a reparse tag that cannot be read is a link).
    /// </summary>
    internal static bool PathHasLink(string root, string full)
    {
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        for (var p = Path.GetFullPath(full).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
             p.Length > rootFull.Length && p.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase); p = Path.GetDirectoryName(p) ?? "")
        {
            if (Ops.PathLinks.IsLink(p)) return true;
        }
        return false;
    }

    // ------------------------------------------------------------------ environment from Connections

    /// <summary>
    /// Null when every binding can be read now. Otherwise nothing starts: a refused run record notes which bindings (by variable and
    /// Connection name, never a value, in missing_env as MissingEnv does) and the returned text says what the person must fix.
    /// </summary>
    private string? BindingRefusal(TaskEvaluation eval, long? askId, string? member, long deliverable, Actor? who, ParamFill? fill)
    {
        if (eval.Task.Def.EnvFromConnections.Count == 0) return null;
        var (_, problems) = TaskProcess.ReadBindings(eval.Task.Def.EnvFromConnections, _connections);
        return problems.Count == 0 ? null : RecordBindingRefusal(eval, problems, askId, member, deliverable, who, fill: fill).Text;
    }

    /// <param name="existing">The run's record when it was made already (at its start); null: a refused record is made.</param>
    private (long Run, string Text) RecordBindingRefusal(TaskEvaluation eval, List<string> problems, long? askId, string? member, long deliverable, Actor? who, long? existing = null,
        ParamFill? fill = null)
    {
        var task = eval.Task;
        long run;
        if (existing is { } id)
        {
            _store.SetMissingEnv(id, string.Join("; ", problems));
            run = id;
        }
        else run = _store.InsertRun(task, eval.Repo.Path, askId, member, eval.Commit, eval.DefinitionHash, eval.FilesHash, eval.ProgramResolved, string.Join("; ", problems), who,
            paramValues: fill?.ValuesJson);
        _store.FinishRun(run, "refused", null, false, null, 0, false, null, null, null, null);
        _store.Call(task, member, deliverable, "deny", "precondition 9", _store.Run(run), who);
        return (run, $"nothing ran: a variable it takes from a Connection cannot be read ({string.Join("; ", problems)}). "
            + "The person must fix the Connection in Settings > Integrations > Connections, or the task.");
    }

    // ------------------------------------------------------------------ one run at a time, the others queued

    /// <summary>Holds a run's keys (its task and its checkout) until it is over; giving them back starts the next queued run.</summary>
    private sealed class Reservation(HostTaskService owner, string[] keys, long runId) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
            lock (owner._gate)
            {
                foreach (var k in keys)
                    if (owner._busy.TryGetValue(k, out var holders))
                    {
                        holders.RemoveAll(h => h.Run == runId);
                        if (holders.Count == 0) owner._busy.Remove(k);
                    }
                owner._running.Remove(runId);
            }
            owner.Pump();
        }
    }

    /// <summary>An allowed run waiting for its turn: what was allowed, and who to wake.</summary>
    private sealed class QueuedRun(long runId, TaskEvaluation eval, ParamFill fill, string[] keys, long? askId, string? member, long deliverable, long causation, string decision, Actor? who)
    {
        public long RunId { get; } = runId;
        public TaskEvaluation Eval { get; } = eval;
        /// <summary>The arguments it runs with (its values checked when it was allowed).</summary>
        public ParamFill Fill { get; } = fill;
        public string[] Keys { get; } = keys;
        public long? AskId { get; } = askId;
        public string? Member { get; } = member;
        public long Deliverable { get; } = deliverable;
        public long Causation { get; } = causation;
        public string Decision { get; } = decision;
        public Actor? Who { get; } = who;
        /// <summary>The run it waits for now, as last written to its record.</summary>
        public long WaitsFor { get; set; }
        /// <summary>Asked with run anyway: it never joins another run nor folds into one.</summary>
        public bool RunAnyway { get; init; }
        public long TaskId => Eval.Task.Id;
        /// <summary>While it waits on another run instead of running itself: that run, why, and the two commits (<see cref="CoverRelations"/>).</summary>
        public long? CoveredBy { get; set; }
        public string? Relation { get; set; }
        public string? CoveredCommit { get; set; }
        public string? CoveringCommit { get; set; }
    }

    /// <summary>
    /// The queued runs in request order (guarded by <see cref="_gate"/>). A run starts when its keys are free for it (no other
    /// task holds one, and fewer runs of its task than its runs-at-once hold the task) and no earlier queued run shares one.
    /// </summary>
    private readonly List<QueuedRun> _queue = [];

    /// <summary>The runs holding their keys now, by run (guarded by <see cref="_gate"/>): what a new request may join or fold into.</summary>
    private readonly Dictionary<long, QueuedRun> _running = [];

    /// <summary>Requests waiting on another run instead of running themselves (guarded by <see cref="_gate"/>).</summary>
    private readonly List<QueuedRun> _covered = [];

    /// <summary>The wake a run that ran gave at its end, kept until the requests it covered are told (<see cref="ReleaseCovered"/>).</summary>
    private readonly ConcurrentDictionary<long, TaskWake> _endWakes = new();

    /// <summary>Completes when a queued run is over: it ran to its end, was refused at its turn, or left the queue.</summary>
    private readonly ConcurrentDictionary<long, TaskCompletionSource> _waiting = new();

    /// <summary>Queued runs the last start found left over (the app closed before they could start): their askers are told by <see cref="WakeLeftQueuedAsync"/>.</summary>
    private List<TaskRunRow> _leftQueued = [];

    /// <summary>Runs the last start found left running (now 'interrupted'): their askers are told once by <see cref="WakeLeftQueuedAsync"/>.</summary>
    private List<TaskRunRow> _leftInterrupted = [];

    /// <summary>Why a queued run the app found at its start did not run.</summary>
    public const string RestartedReason = "the app restarted before it could start";
    public const string CancelledByPerson = "cancelled by the person";
    public const string CancelledByAgent = "cancelled by the agent";

    private static string TaskKey(HostTask t) => "task:" + t.Id;
    private static string RepoKey(string path) => "repo:" + Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    private static string[] KeysOf(TaskEvaluation eval) => [TaskKey(eval.Task), RepoKey(eval.Repo.Path)];

    /// <summary>What a queued run's answer, its record and its asker's wake say.</summary>
    public static string WaitsText(long aheadRunId, string aheadTask) => $"Allowed: waits for run {aheadRunId} ({aheadTask}) to finish";

    /// <summary>
    /// Under the gate: the run a run of <paramref name="taskId"/> with <paramref name="keys"/> would wait for, queued at
    /// <paramref name="before"/> (the latest earlier queued run sharing a key, else a run holding a key it cannot share); 0 when none.
    /// </summary>
    private long AheadOf(string[] keys, long taskId, int before)
    {
        for (var i = before - 1; i >= 0; i--)
            if (_queue[i].Keys.Intersect(keys).Any()) return _queue[i].RunId;
        return Blocker(keys, taskId);
    }

    /// <summary>
    /// Under the gate: a run holding a key a run of <paramref name="taskId"/> cannot share, or 0. Runs of one task share its
    /// checkout and its task key up to the task's runs-at-once; a run of another task shares nothing.
    /// </summary>
    private long Blocker(string[] keys, long taskId)
    {
        foreach (var k in keys)
        {
            if (!_busy.TryGetValue(k, out var holders) || holders.Count == 0) continue;
            if (holders.FirstOrDefault(h => h.Task != taskId) is { Run: > 0 } other) return other.Run;
            if (k.StartsWith("task:", StringComparison.Ordinal) && holders.Count >= RunsAtOnceOf(taskId)) return holders[0].Run;
        }
        return 0;
    }

    /// <summary>The task's runs-at-once as saved now (1 when it is gone).</summary>
    private int RunsAtOnceOf(long taskId) => Math.Clamp(_store.TaskById(taskId)?.Def.RunsAtOnce ?? 1, 1, HostTaskRules.MaxRunsAtOnce);

    /// <summary>Under the gate: the run takes its keys and is one of the runs going.</summary>
    private Reservation Take(QueuedRun q)
    {
        foreach (var k in q.Keys)
        {
            if (!_busy.TryGetValue(k, out var holders)) _busy[k] = holders = [];
            holders.Add((q.RunId, q.TaskId));
        }
        _running[q.RunId] = q;
        return new Reservation(this, q.Keys, q.RunId);
    }

    private string TaskNameOfRun(long runId) => _store.Run(runId)?.TaskName ?? "another task";

    /// <summary>The run is over (or never started): whoever waits for it (<see cref="WaitForRunAsync"/>) goes on.</summary>
    private void Settle(long runId)
    {
        // The requests it covered get its result, or run on their own, before anyone waiting for it goes on.
        try { ReleaseCovered(runId); }
        catch (Exception e) when (e is not OutOfMemoryException) { _log?.Invoke($"run {runId}: the requests it covered could not be settled: {e.Message}"); }
        _endWakes.TryRemove(runId, out _);
        if (_waiting.TryRemove(runId, out var w)) w.TrySetResult();
    }

    /// <summary>
    /// Under one lock: when neither the task nor its checkout is held and no queued run shares either, the keys are taken and a
    /// 'running' record is made (the reservation is returned); otherwise a 'queued' record is made behind the run ahead of it.
    /// </summary>
    private (Reservation? Reservation, long RunId, long Ahead) ReserveOrQueue(TaskEvaluation eval, ParamFill fill, long? askId, string? member, long deliverable, long causation,
        string decision, Actor? who, bool runAnyway = false)
    {
        var task = eval.Task;
        var keys = KeysOf(eval);
        lock (_gate)
        {
            var ahead = AheadOf(keys, task.Id, _queue.Count);
            if (ahead == 0)
            {
                var runId = _store.InsertRun(task, eval.Repo.Path, askId, member, eval.Commit, eval.DefinitionHash, eval.FilesHash, eval.ProgramResolved, null, who, deliverable, causation,
                    fill.ValuesJson);
                var reservation = Take(new QueuedRun(runId, eval, fill, keys, askId, member, deliverable, causation, decision, who) { RunAnyway = runAnyway });
                // The record is there before the process: a caller that finds it waits until the run is over.
                _waiting[runId] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return (reservation, runId, 0);
            }
            var queued = _store.InsertQueued(task, eval.Repo.Path, askId, member, eval.Commit, eval.DefinitionHash, eval.FilesHash, eval.ProgramResolved, who, ahead, deliverable, causation,
                fill.ValuesJson);
            _queue.Add(new QueuedRun(queued, eval, fill, keys, askId, member, deliverable, causation, decision, who) { WaitsFor = ahead, RunAnyway = runAnyway });
            _waiting[queued] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return (null, queued, ahead);
        }
    }

    // ------------------------------------------------------------------ joining a duplicate, folding an ancestor commit

    /// <summary>"joined run 12 (same task and values)" / "covered by run 12 (1a2b3c4 is an ancestor of 5d6e7f8)".</summary>
    public static string CoverText(long runId, string? relation, string? commit, string? coveringCommit) =>
        CoverText(runId.ToString(System.Globalization.CultureInfo.InvariantCulture), relation, commit, coveringCommit);

    /// <summary>The same with the covering run as it is shown ("ENG-T197", or the bare number for a team without a key).</summary>
    public static string CoverText(string shownRun, string? relation, string? commit, string? coveringCommit) =>
        relation == CoverRelations.Ancestor
            ? $"covered by run {shownRun} ({TaskPinning.Short(commit ?? "")} is an ancestor of {TaskPinning.Short(coveringCommit ?? "")})"
            : $"joined run {shownRun} (same task and values)";

    private static string CoverText(QueuedRun q) => CoverText(q.CoveredBy ?? 0, q.Relation, q.CoveredCommit, q.CoveringCommit);

    private static string Capital(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    /// <summary>The same task and team, at the same checkout commit, definition and pinned files: what joining or folding requires besides the values.</summary>
    private static bool SameBase(QueuedRun a, QueuedRun b) =>
        a.TaskId == b.TaskId && a.Eval.Task.TeamId == b.Eval.Task.TeamId && a.Eval.Commit == b.Eval.Commit
        && a.Eval.DefinitionHash == b.Eval.DefinitionHash && a.Eval.FilesHash == b.Eval.FilesHash;

    private static bool SameValues(QueuedRun a, QueuedRun b) => a.Fill.Passed.SequenceEqual(b.Fill.Passed);

    private static Dictionary<string, string> ValuesOf(ParamFill f) => f.Passed.ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);

    private static List<string> CommitParams(HostTaskDef d) => [.. d.Params.Where(p => p.Kind == ParamKinds.Commit).Select(p => p.Name)];

    /// <summary>
    /// The first commit value of <paramref name="a"/> that differs from <paramref name="b"/>'s, with <paramref name="b"/>'s; null when
    /// every commit value is the same.
    /// </summary>
    private static (string Commit, string Covering)? FirstDifferentCommit(QueuedRun a, QueuedRun b)
    {
        var va = ValuesOf(a.Fill);
        var vb = ValuesOf(b.Fill);
        foreach (var c in CommitParams(a.Eval.Task.Def))
            if (va.TryGetValue(c, out var x) && vb.TryGetValue(c, out var y) && x != y) return (x, y);
        return null;
    }

    /// <summary>
    /// Whether <paramref name="older"/> folds into <paramref name="newer"/>: the task has a commit parameter, every other value is
    /// equal, and each commit value of the older is the newer's or an ancestor of it in the task's repository (at least one
    /// differs). Never across teams, tasks or different non-commit values.
    /// </summary>
    private static async Task<bool> FoldsIntoAsync(QueuedRun older, QueuedRun newer, CancellationToken ct)
    {
        if (!SameBase(older, newer) || !older.Eval.InRepo) return false;
        var commits = CommitParams(older.Eval.Task.Def);
        if (commits.Count == 0) return false;
        var o = ValuesOf(older.Fill);
        var n = ValuesOf(newer.Fill);
        if (o.Count != n.Count || o.Any(kv => !commits.Contains(kv.Key) && (!n.TryGetValue(kv.Key, out var v) || v != kv.Value))) return false;
        var differs = false;
        foreach (var c in commits)
        {
            if (!o.TryGetValue(c, out var a) || !n.TryGetValue(c, out var b)) return false;
            if (a == b) continue;
            if (!await IsAncestorAsync(older.Eval.Git, a, b, ct)) return false;
            differs = true;
        }
        return differs;
    }

    /// <summary>git merge-base --is-ancestor: false on any git error.</summary>
    private static async Task<bool> IsAncestorAsync(RepoGit git, string ancestor, string of, CancellationToken ct)
    {
        if (!TaskParams.IsHexSha(ancestor) || !TaskParams.IsHexSha(of)) return false;
        try { return (await git.TryAsync(ct, "merge-base", "--is-ancestor", ancestor, of)).ExitCode == 0; }
        catch (Exception e) when (e is GitException or IOException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }

    /// <summary>Under the gate: the runs going or queued (not covered) of the same task, team, checkout commit and pinned files: running ones first.</summary>
    private List<(QueuedRun Run, bool Running)> OthersLike(QueuedRun probe) =>
    [
        .. _running.Values.Where(r => r.RunId != probe.RunId && SameBase(r, probe)).OrderBy(r => r.RunId).Select(r => (r, true)),
        .. _queue.Where(r => r.RunId != probe.RunId && SameBase(r, probe)).Select(r => (r, false)),
    ];

    private bool IsGoing(long runId) => _running.ContainsKey(runId) || _queue.Any(q => q.RunId == runId);

    private QueuedRun? GoingRun(long runId) => _running.GetValueOrDefault(runId) ?? _queue.FirstOrDefault(q => q.RunId == runId);

    /// <summary>
    /// Under the gate: <paramref name="q"/> waits on <paramref name="target"/> instead of running itself (its record says so), and so
    /// does every request that waited on <paramref name="q"/>.
    /// </summary>
    private void Cover(QueuedRun q, QueuedRun target)
    {
        foreach (var x in _covered.Where(x => x.CoveredBy == q.RunId).ToList()) SetCover(x, target);
        SetCover(q, target);
        if (!_covered.Contains(q)) _covered.Add(q);
    }

    private void SetCover(QueuedRun q, QueuedRun target)
    {
        var diff = FirstDifferentCommit(q, target);
        q.CoveredBy = target.RunId;
        q.WaitsFor = target.RunId;
        q.Relation = diff is null ? CoverRelations.Same : CoverRelations.Ancestor;
        if (diff is { } d) (q.CoveredCommit, q.CoveringCommit) = (d.Commit, d.Covering);
        else q.CoveredCommit = q.CoveringCommit = CommitParams(q.Eval.Task.Def).Select(c => ValuesOf(q.Fill).GetValueOrDefault(c)).FirstOrDefault(v => v is not null);
        _store.SetCovered(q.RunId, target.RunId, q.Relation, q.CoveredCommit, q.CoveringCommit);
    }

    /// <summary>
    /// Where a request that would run goes: it joins a run of the same task and values going or queued, or folds into one whose
    /// commit its commit is an ancestor of (unless <paramref name="runAnyway"/>); otherwise it starts or is queued as before, and
    /// the queued requests whose commit is an ancestor of its own fold into it. <c>Covered</c> is set when it joined or folded.
    /// </summary>
    private async Task<(Reservation? Reservation, long RunId, long Ahead, string? Covered)> PlaceAsync(TaskEvaluation eval, ParamFill fill, long? askId, string? member,
        long deliverable, long causation, string decision, Actor? who, bool runAnyway, CancellationToken ct)
    {
        var probe = new QueuedRun(0, eval, fill, KeysOf(eval), askId, member, deliverable, causation, decision, who) { RunAnyway = runAnyway };
        List<(QueuedRun Run, bool Running)> others;
        lock (_gate) others = OthersLike(probe);
        QueuedRun? into = null;
        var older = new List<QueuedRun>();
        if (!runAnyway) into = others.Select(o => o.Run).FirstOrDefault(o => SameValues(o, probe));
        if (into is null)
            foreach (var (other, running) in others)
            {
                if (!runAnyway && await FoldsIntoAsync(probe, other, ct))
                {
                    into = other;
                    break;
                }
                if (!running && !other.RunAnyway && await FoldsIntoAsync(other, probe, ct)) older.Add(other);
            }

        // The decision and the reservation are one step under the lock: another request that placed itself while this one waited on
        // git is seen now, so two identical requests never both start.
        QueuedRun? joined = null;
        long coveredId = 0;
        string? coveredText = null;
        Reservation? reservation;
        long runId, ahead;
        lock (_gate)
        {
            if (!runAnyway)
            {
                var same = OthersLike(probe).Select(o => o.Run).FirstOrDefault(o => SameValues(o, probe));
                if (same is not null) into = same;
            }
            if (into is not null && IsGoing(into.RunId))
            {
                var id = _store.InsertQueued(eval.Task, eval.Repo.Path, askId, member, eval.Commit, eval.DefinitionHash, eval.FilesHash, eval.ProgramResolved, who, into.RunId,
                    deliverable, causation, fill.ValuesJson);
                var q = new QueuedRun(id, eval, fill, probe.Keys, askId, member, deliverable, causation, decision, who);
                _waiting[id] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Cover(q, into);
                (joined, coveredId, coveredText) = (into, id, CoverText(q));
                (reservation, runId, ahead) = (null, id, into.RunId);
            }
            else
                (reservation, runId, ahead) = ReserveOrQueue(eval, fill, askId, member, deliverable, causation, decision, who, runAnyway);
        }
        if (joined is not null)
        {
            await RecordInputAsync(coveredId, eval, fill, ct);
            return (null, coveredId, joined.RunId, coveredText);
        }
        if (older.Count > 0)
        {
            await FoldIntoAsync(older, runId, ct);
            // A request folded into this one no longer stands ahead of it: the answer names the run it waits for now.
            if (reservation is null)
                lock (_gate)
                    if (_queue.FirstOrDefault(q => q.RunId == runId) is { WaitsFor: > 0 } still) ahead = still.WaitsFor;
        }
        return (reservation, runId, ahead, null);
    }

    /// <summary>The queued requests in <paramref name="older"/> that still wait fold into run <paramref name="runId"/>; each asker is told.</summary>
    private async Task FoldIntoAsync(List<QueuedRun> older, long runId, CancellationToken ct)
    {
        var folded = new List<QueuedRun>();
        lock (_gate)
        {
            if (GoingRun(runId) is not { } target) return;
            foreach (var o in older)
            {
                if (!_queue.Remove(o)) continue; // it started or left meanwhile
                Cover(o, target);
                folded.Add(o);
            }
            RefreshWaitsFor();
        }
        foreach (var o in folded)
        {
            await RecordInputAsync(o.RunId, o.Eval, o.Fill, ct);
            TellCovered(o);
        }
        if (folded.Count > 0) Pump();
    }

    /// <summary>Keeps the input hash and tested commit on a request's row that never starts a process of its own (a joined or folded one), so a lookup by input hash finds it.</summary>
    private async Task RecordInputAsync(long runId, TaskEvaluation eval, ParamFill fill, CancellationToken ct)
    {
        try
        {
            var (hash, commit) = await InputHashOfAsync(eval, fill, ct);
            _store.SetRunInput(runId, hash, commit);
        }
        catch (Exception e) when (e is not OutOfMemoryException and not OperationCanceledException) { _log?.Invoke($"run {runId}: its input hash was not written: {e.Message}"); }
    }

    private void TellCovered(QueuedRun q)
    {
        if (q.Member is null) return;
        _ = WakeAsync(new TaskWake(q.Eval.Task.TeamId, q.Member, q.Deliverable, q.Causation,
            $"task {q.Eval.Task.Def.Name}: run {q.RunId}{q.Fill.Shown} is {CoverText(q)}: it waits for that run and gets its result. You will be woken with the result.") { Progress = true });
    }

    /// <summary>
    /// A queued run's turn came: when a run of the same task and values is running, or one of a commit its commit is an ancestor
    /// of is running or queued, it waits on that one instead (its keys go back). True when it did.
    /// </summary>
    private async Task<bool> CoverAtTurnAsync(QueuedRun q, Reservation reservation)
    {
        if (q.RunAnyway) return false;
        List<(QueuedRun Run, bool Running)> others;
        lock (_gate) others = OthersLike(q);
        QueuedRun? into = null;
        // The same values join only a run already running (one queued behind it would only make it wait longer).
        foreach (var (other, running) in others)
            if ((running && SameValues(other, q)) || await FoldsIntoAsync(q, other, CancellationToken.None))
            {
                into = other;
                break;
            }
        if (into is null) return false;
        lock (_gate)
        {
            if (!IsGoing(into.RunId)) return false;
            Cover(q, into);
        }
        reservation.Dispose();
        await RecordInputAsync(q.RunId, q.Eval, q.Fill, CancellationToken.None);
        TellCovered(q);
        return true;
    }

    /// <summary>
    /// A run is over: each request waiting on it gets its result when it passed (a request of the same task and values: when it
    /// ran at all), and otherwise is queued again on its own for its own values, its asker told why.
    /// </summary>
    private void ReleaseCovered(long runId)
    {
        List<QueuedRun> mine;
        lock (_gate)
        {
            mine = [.. _covered.Where(c => c.CoveredBy == runId)];
            if (mine.Count == 0) return;
            foreach (var c in mine) _covered.Remove(c);
        }
        var run = _store.Run(runId);
        _endWakes.TryGetValue(runId, out var endWake);
        var ran = run is { State: "done" or "stopped" } && (run.ExitCode is not null || run.TimedOut || run.KilledBy is not null);
        var passed = run is { State: "done", ExitCode: 0, TimedOut: false, KilledBy: null };
        var requeued = false;
        foreach (var c in mine)
        {
            var name = c.Eval.Task.Def.Name;
            var cover = CoverText(c);
            if (run is not null && (c.Relation == CoverRelations.Same ? ran : passed))
            {
                _store.CopyRunReport(runId, c.RunId);
                _store.FinishRun(c.RunId, run.State, run.ExitCode, run.TimedOut, run.KilledBy, run.OutputBytes, run.Truncated, run.LogPath, run.LogSha256, run.HeadAfter, run.DirtyAfter);
                _store.MarkAttached(runId, c.RunId);
                var row = _store.Run(c.RunId);
                if (_store.TaskById(c.TaskId) is { } t) _store.Call(t, c.Member, c.Deliverable, c.Decision, cover, row, c.Who);
                if (c.Member is not null)
                {
                    var body = endWake?.Text.Split('\n', 2) is { Length: 2 } parts ? "\n" + parts[1] : "";
                    _ = WakeAsync(new TaskWake(c.Eval.Task.TeamId, c.Member, c.Deliverable, c.Causation,
                        $"task {name}: run {c.RunId}{c.Fill.Shown} {cover}, which ended: {(run is null ? "over" : HostTaskRunText.Outcome(run))}{At(run?.CommitSha)}{body}")
                    {
                        Run = row, Tail = endWake?.Tail, Def = c.Eval.Task.Def,
                    });
                }
                Settle(c.RunId);
                continue;
            }

            var verb = run?.State switch { "done" => "failed", "stopped" => "was stopped", _ => "did not run" };
            var what = c.CoveredCommit is { } commit ? TaskPinning.Short(commit) : "this request";
            var note = $"run {runId} {verb}, so {what} runs on its own as run {c.RunId}";
            long ahead;
            lock (_gate)
            {
                c.CoveredBy = null;
                c.Relation = c.CoveredCommit = c.CoveringCommit = null;
                var at = _queue.FindIndex(x => x.RunId > c.RunId);
                if (at < 0) at = _queue.Count;
                _queue.Insert(at, c);
                ahead = AheadOf(c.Keys, c.TaskId, at);
                c.WaitsFor = ahead;
                _store.ClearCovered(c.RunId, ahead == 0 ? null : ahead, note);
            }
            requeued = true;
            if (c.Member is not null)
                _ = WakeAsync(new TaskWake(c.Eval.Task.TeamId, c.Member, c.Deliverable, c.Causation,
                    $"task {name}: {note}. You will be woken when it starts and with the result.") { Progress = true });
        }
        if (requeued) Pump();
    }

    /// <summary>
    /// Starts every queued run whose turn came (its keys free, no earlier queued run sharing one), and writes who each of the
    /// others waits for now. Called whenever a run gives its keys back or a queued run leaves.
    /// </summary>
    private void Pump()
    {
        var starting = new List<(QueuedRun Run, Reservation Reservation)>();
        lock (_gate)
        {
            var blocked = new HashSet<string>(_busy.Comparer);
            for (var i = 0; i < _queue.Count;)
            {
                var q = _queue[i];
                if (q.Keys.Any(blocked.Contains) || Blocker(q.Keys, q.TaskId) != 0)
                {
                    foreach (var k in q.Keys) blocked.Add(k);
                    i++;
                    continue;
                }
                _queue.RemoveAt(i);
                starting.Add((q, Take(q)));
            }
            RefreshWaitsFor();
        }
        foreach (var (run, reservation) in starting) _ = Task.Run(() => StartQueuedAsync(run, reservation));
    }

    /// <summary>Under the gate: each queued run's record names the run it waits for now.</summary>
    private void RefreshWaitsFor()
    {
        for (var i = 0; i < _queue.Count; i++)
        {
            var q = _queue[i];
            var ahead = AheadOf(q.Keys, q.TaskId, i);
            if (ahead == 0 || ahead == q.WaitsFor) continue;
            try
            {
                _store.SetWaitsFor(q.RunId, ahead);
                q.WaitsFor = ahead;
            }
            catch (Exception e) when (e is not OutOfMemoryException) { _log?.Invoke($"run {q.RunId}: the run it waits for was not written: {e.Message}"); }
        }
    }

    /// <summary>A queued run's turn: the checks again, then the run, or its refusal (which gives the keys to the next one).</summary>
    private async Task StartQueuedAsync(QueuedRun q, Reservation reservation)
    {
        var name = q.Eval.Task.Def.Name;
        try
        {
            string? refused = null;
            TaskEvaluation? fresh = null;
            string? head = null;
            if (_store.TaskById(q.Eval.Task.Id) is not { } task) refused = "the task was deleted while the run waited";
            else
            {
                (fresh, var refusal) = await EvaluateAsync(task, strict: true, CancellationToken.None);
                if (refusal is not null) refused = refusal.Message;
                else if (fresh!.Commit != q.Eval.Commit || fresh.DefinitionHash != q.Eval.DefinitionHash || fresh.FilesHash != q.Eval.FilesHash)
                {
                    refused = "what would run changed while it waited (the base branch, the task or a file it runs); ask again";
                    head = fresh.InRepo ? fresh.Commit : null;
                }
            }
            if (refused is not null)
            {
                _store.EndQueued(q.RunId, "refused", refused, head);
                if (_store.TaskById(q.Eval.Task.Id) is { } t) _store.Call(t, q.Member, q.Deliverable, "deny", "refused when its turn came", _store.Run(q.RunId), q.Who);
                reservation.Dispose();
                if (q.Member is not null)
                    await WakeAsync(new TaskWake(q.Eval.Task.TeamId, q.Member, q.Deliverable, q.Causation, $"task {name}: nothing ran (run {q.RunId}) when its turn came: {refused}")
                    {
                        Run = _store.Run(q.RunId),
                    });
                Settle(q.RunId);
                return;
            }
            // A run of the same values, or of a commit this one's is an ancestor of, may be going by now: this one waits on it instead.
            if (await CoverAtTurnAsync(q, reservation)) return;
            if (!_store.StartQueued(q.RunId, fresh!.Commit, fresh.DefinitionHash, fresh.FilesHash, fresh.ProgramResolved, null))
            {
                reservation.Dispose();
                Settle(q.RunId);
                return;
            }
            if (q.Member is not null)
                await WakeAsync(new TaskWake(q.Eval.Task.TeamId, q.Member, q.Deliverable, q.Causation,
                    $"started: run {q.RunId} of task {name}{At(fresh.Commit)}{q.Fill.Shown}: its turn came. You will be woken with the result.") { Progress = true });
            // From here the run settles its waiters itself: when it is over, or refused at its start.
            await StartRunAsync(reservation, q.RunId, fresh, q.Fill, q.AskId, q.Member, q.Deliverable, q.Causation, q.Decision, q.Who, CancellationToken.None);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            _log?.Invoke($"task {name} run {q.RunId}: the queued run could not start: {e.Message}");
            try { _store.EndQueued(q.RunId, "refused", "could not start: " + e.Message); }
            catch (Exception x) when (x is not OutOfMemoryException) { }
            reservation.Dispose();
            Settle(q.RunId);
        }
    }

    /// <summary>
    /// Takes a queued run out of the queue: it ends 'not-run' with <paramref name="reason"/>, its asker is told, and the others
    /// keep their order. <paramref name="requester"/>: only a run that one asked for. False when it is not queued (any more).
    /// </summary>
    public bool CancelQueued(long runId, string reason, string? requester = null)
    {
        QueuedRun? q;
        lock (_gate)
        {
            // A request waiting on another run (joined or folded) leaves the same way; the run it waited on goes on.
            q = _queue.FirstOrDefault(x => x.RunId == runId) ?? _covered.FirstOrDefault(x => x.RunId == runId);
            if (q is null || (requester is not null && !string.Equals(q.Member, requester, StringComparison.OrdinalIgnoreCase))) return false;
            if (!_queue.Remove(q)) _covered.Remove(q);
            _store.EndQueued(runId, "not-run", reason);
            // The requests waiting on it wait on what it waited on, or run on their own.
            if (q.CoveredBy is { } by && GoingRun(by) is { } target)
                foreach (var x in _covered.Where(x => x.CoveredBy == runId).ToList()) SetCover(x, target);
            RefreshWaitsFor();
        }
        var run = _store.Run(runId);
        if (_store.TaskById(q.Eval.Task.Id) is { } task) _store.Call(task, q.Member, q.Deliverable, "cancelled", reason, run, Who);
        if (q.Member is not null)
            _ = WakeAsync(new TaskWake(q.Eval.Task.TeamId, q.Member, q.Deliverable, q.Causation, $"task {q.Eval.Task.Def.Name}: run {runId} did not run: it was {reason} while it waited.")
            {
                Run = run,
            });
        Settle(runId);
        Pump();
        return true;
    }

    /// <summary>
    /// After <see cref="Recover"/>: each asker of a run that was queued when the app closed is told it did not run. Never
    /// throws; a wake that fails is logged.
    /// </summary>
    public async Task WakeLeftQueuedAsync()
    {
        // A run cut off when the app or the computer stopped: the member that asked is told once (the list is taken).
        // A person's own run (no requester) wakes nobody.
        foreach (var run in Interlocked.Exchange(ref _leftInterrupted, []))
        {
            if (run.RequestedBy is not { Length: > 0 } member) continue;
            await WakeAsync(new TaskWake(run.TeamId, member, run.Deliverable ?? 0, run.CausationSeq ?? 0,
                $"task {run.TaskName}: run {run.Id} was {HostTaskRunText.Interrupted} while it ran; it did not finish. Ask again if it is still needed.") { Run = run });
        }
        var left = Interlocked.Exchange(ref _leftQueued, []);
        foreach (var run in left)
        {
            if (run.RequestedBy is not { Length: > 0 } member) continue;
            await WakeAsync(new TaskWake(run.TeamId, member, run.Deliverable ?? 0, run.CausationSeq ?? 0,
                $"task {run.TaskName}: run {run.Id} did not run: {RestartedReason}. Ask again if it is still needed.") { Run = _store.Run(run.Id) ?? run });
        }
    }

    // ------------------------------------------------------------------ running

    /// <returns>The warning that the checkout is behind origin (null: none, or nothing ran).</returns>
    /// <param name="fill">The arguments it runs with: each parameter's place filled with its checked value.</param>
    private async Task<string?> StartRunAsync(Reservation reservation, long runId, TaskEvaluation eval, ParamFill fill, long? askId, string? member, long deliverable, long causation,
        string decision, Actor? who, CancellationToken ct)
    {
        var task = eval.Task;
        string? behind;
        try
        {
            // The recheck an instant before spawning: still on the base branch at the commit the decision was made for, still clean.
            var head = eval.Commit;
            var dirty = false;
            string? changed = null;
            if (eval.InRepo)
            {
                head = await eval.Git.RevAsync("HEAD", ct) ?? "";
                dirty = (await eval.Git.ChangesAsync(ct)).Stdout.Length > 0;
                if (head != eval.Commit) changed = "the checkout moved to another commit";
                else if (dirty) changed = "the checkout is no longer clean";
            }
            // A file pinned by its bytes (outside every repository) is read again: it is the file that runs.
            if (changed is null && eval.Pins.Files.Any(f => Path.IsPathFullyQualified(f.Path)))
            {
                var (again, _) = await EvaluateAsync(task, strict: true, ct);
                if (again is null || again.FilesHash != eval.FilesHash || again.DefinitionHash != eval.DefinitionHash) changed = "a file the command runs changed";
            }
            if (changed is not null)
            {
                var why = changed;
                _store.FinishRun(runId, "refused", null, false, null, 0, false, null, null, eval.InRepo ? head : null, eval.InRepo ? dirty : null, notRunReason: $"{why} between the decision and the start");
                _store.Call(task, member, deliverable, "deny", "checkout changed before start", _store.Run(runId), who);
                reservation.Dispose();
                if (member is not null) await WakeAsync(new TaskWake(task.TeamId, member, deliverable, causation, $"task {task.Def.Name}: nothing ran, {why} between the decision and the start. Ask again."));
                Settle(runId);
                return null;
            }

            // The bound secrets are read now, at the start: a value replaced in the Connection since the approval is the one used.
            var (bound, problems) = TaskProcess.ReadBindings(task.Def.EnvFromConnections, _connections);
            if (problems.Count > 0)
            {
                var (_, text) = RecordBindingRefusal(eval, problems, askId, member, deliverable, who, runId);
                reservation.Dispose();
                if (member is not null) await WakeAsync(new TaskWake(task.TeamId, member, deliverable, causation, $"task {task.Def.Name}: {text}"));
                Settle(runId);
                return null;
            }
            // What the result will depend on, kept with the run so a later request can find a pass on the same inputs.
            var (inputHash, testedCommit) = await InputHashOfAsync(eval, fill, ct);
            _store.SetRunInput(runId, inputHash, testedCommit);
            // Only a warning: the run starts whatever it says.
            behind = await BehindOriginAsync(eval, ct);
            var (env, missing, secrets) = TaskProcess.BuildEnvironment(task.Def.EnvNames, _readEnv);
            if (ShimDir is { } shims) TaskProcess.PutUtf8AzureCliFirst(env, shims);
            foreach (var (name, value) in bound)
            {
                env[name] = value;
                secrets.AddRange(TaskProcess.MaskedParts(value));
            }
            // After the declared and bound values: nothing a task names can replace what says who started the program.
            env["YAWBLE_HOST_TASK"] = task.Def.Name;
            if (TeamNameOrNull(task.TeamId) is { Length: > 0 } teamName) env["YAWBLE_TEAM"] = teamName;
            if (missing.Count > 0) _store.SetMissingEnv(runId, string.Join(",", missing));
            var logName = LogFileName(task.Def.Name, task.TeamId, runId);
            var logPath = Path.Combine(_docsRootOf(task.TeamId), "task-runs", logName);
            if (task.Def.ReusePassedOf.Count > 0)
                if (await WritePassedRunsAsync(task, eval, testedCommit, runId, Path.Combine(Path.GetDirectoryName(logPath)!, Path.GetFileNameWithoutExtension(logName) + ".passed-runs.json"), ct) is { } passedRuns)
                    env["YAWBLE_PASSED_RUNS"] = passedRuns;
            var collector = _collectors[runId] = new HostRunCollector();
            var options = new TaskProcessOptions
            {
                Program = eval.ProgramResolved, Args = fill.Args, WorkingDirectory = eval.WorkdirPath, Environment = env,
                Timeout = SecondLength * task.Def.TimeoutSeconds, LogPath = logPath, SecretValues = secrets, LogCapBytes = LogCapBytes,
                KeepPath = task.Def.EnvNames.Contains("PATH", StringComparer.Ordinal),
                OnLine = line => collector.Feed(line, _clock.GetUtcNow()),
            };
            var cts = new CancellationTokenSource();
            _liveLogs[runId] = logPath; // before the run starts: a quick one removes it when it is over
            var done = Task.Run(() => ExecuteAsync(reservation, eval, runId, options, missing, member, deliverable, causation, decision, who, cts, behind));
            _active[runId] = (cts, done);
            _ = done.ContinueWith(_ => Settle(runId), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
        catch (Exception e)
        {
            // Nothing started: the record says so, and the keys go to the next queued run.
            try { _store.FinishRun(runId, "refused", null, false, null, 0, false, null, null, null, null, notRunReason: "could not start: " + e.Message); }
            catch (Exception x) when (x is not OutOfMemoryException) { }
            reservation.Dispose();
            Settle(runId);
            throw;
        }
        return behind;
    }

    /// <summary>The run that answers a request on the input hash a run of <paramref name="eval"/> would have (<see cref="HostTaskStore.EndedRun"/>); null when none does or nothing can be compared.</summary>
    private async Task<TaskRunRow?> ReusableAsync(TaskEvaluation eval, ParamFill fill, CancellationToken ct)
    {
        var (hash, _) = await InputHashOfAsync(eval, fill, ct);
        return hash is null ? null : _store.EndedRun(eval.Task.TeamId, eval.Task.Def.Name, hash);
    }

    /// <summary>
    /// Writes the passes a run of <paramref name="task"/> may skip to <paramref name="file"/> as UTF-8 JSON
    /// <c>[{"program","commit","run","inputHash","result":"passed"}]</c>: for each program named in its ReusePassedOf, the latest
    /// passed run of the team on the input hash that program has at <paramref name="testedCommit"/>, else a "none" entry
    /// (<see cref="PassedRunEntry"/>). A program the team has not saved is left out; a run outside a repository writes <c>[]</c>;
    /// a lookup or write error is logged once and leaves the file out (null is returned), and the run starts anyway.
    /// </summary>
    private async Task<string?> WritePassedRunsAsync(HostTask task, TaskEvaluation eval, string? testedCommit, long runId, string file, CancellationToken ct)
    {
        var records = new System.Text.Json.Nodes.JsonArray();
        try
        {
            if (eval.InRepo && testedCommit is not null)
            {
                var tree = await TrackedTree.ReadAsync(eval.Git, testedCommit, ct);
                foreach (var name in task.Def.ReusePassedOf)
                {
                    if (_store.Task(task.TeamId, name) is not { } other) continue;
                    records.Add(PassedRunEntry(task.TeamId, other, tree, testedCommit));
                }
            }
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, records.ToJsonString(), new UTF8Encoding(false), ct);
            _log?.Invoke($"task {task.Def.Name} run {runId}: {records.Count} earlier pass(es) of {string.Join(", ", task.Def.ReusePassedOf)} listed in {file}");
            return file;
        }
        catch (Exception e) when (e is not OutOfMemoryException and not OperationCanceledException)
        {
            _log?.Invoke($"task {task.Def.Name} run {runId}: earlier passes could not be looked up ({e.Message}); the run starts with none");
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                await File.WriteAllTextAsync(file, "[]", new UTF8Encoding(false), ct);
                return file;
            }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException) { return null; }
        }
    }

    /// <summary>
    /// The one lookup behind YAWBLE_PASSED_RUNS and the host_task_passed_runs tool, so the hash cannot drift: the input hash of
    /// <paramref name="program"/> at <paramref name="commit"/> (its <paramref name="tree"/>), and the latest passed run of the team on it as
    /// <c>{"program","commit","run","inputHash","result":"passed"}</c>. With no such pass the entry is
    /// <c>{"program","commit","inputHash","result":"none","why","last"}</c>, <c>last</c> being the program's latest ended run of the team or null.
    /// A run answered by reuse is never a pass itself (its original is).
    /// </summary>
    internal System.Text.Json.Nodes.JsonObject PassedRunEntry(long teamId, HostTask program, TrackedTree tree, string commit)
    {
        var name = program.Def.Name;
        var effective = program.Def.ForOs(HostOs.Current) ?? program.Def;
        var hash = HostTaskInputs.Hash(program.Def.Inputs, tree, name, HostTaskRpc.CommandLine(effective), new Dictionary<string, string>());
        if (_store.PassedRun(teamId, name, hash) is { } passed)
            return new System.Text.Json.Nodes.JsonObject
            {
                ["program"] = name, ["commit"] = passed.RecordCommit, ["run"] = RunTag(passed), ["inputHash"] = hash, ["result"] = "passed",
            };
        var last = _store.RunRecords(new RunRecordFilter(name, teamId, null, null, null, null, null), 1).FirstOrDefault();
        var why = last is null ? "no run recorded"
            : last.Result == RunResults.Failed ? "last run failed"
            : last.Result == RunResults.Stopped ? "last run stopped"
            : "inputs differ";
        return new System.Text.Json.Nodes.JsonObject
        {
            ["program"] = name, ["commit"] = commit, ["inputHash"] = hash, ["result"] = "none", ["why"] = why,
            ["last"] = last is null ? null : new System.Text.Json.Nodes.JsonObject
            {
                ["run"] = RunTag(last), ["commit"] = last.RecordCommit, ["inputHash"] = last.InputHash, ["result"] = last.Result,
            },
        };
    }

    private string RunTag(TaskRunRow run)
    {
        var shown = ShownRun(run.TeamId, run.Id);
        return shown.Contains('T') ? shown : "T" + shown;
    }

    /// <summary>
    /// The host_task_passed_runs answer: <see cref="PassedRunEntry"/> for each of <paramref name="programs"/> of the team at <paramref name="commit"/>
    /// (a sha or ref of the program's repository, answered as the full sha). Throws ArgumentException (one line) for an unknown program, a program
    /// outside a repository, or an unknown commit.
    /// </summary>
    public async Task<System.Text.Json.Nodes.JsonArray> PassedRunsAsync(long teamId, IReadOnlyList<string> programs, string commit, CancellationToken ct)
    {
        if (programs.Count == 0) throw new ArgumentException("name at least one program");
        if (string.IsNullOrWhiteSpace(commit)) throw new ArgumentException("'commit' is required");
        var result = new System.Text.Json.Nodes.JsonArray();
        foreach (var name in programs.Distinct(StringComparer.Ordinal))
        {
            var program = _store.Task(teamId, name) ?? throw new ArgumentException($"unknown program '{name}'");
            var def = program.Def.ForOs(HostOs.Current) ?? program.Def;
            if (def.Folder is not null) throw new ArgumentException($"program '{name}' runs outside a repository: it has no commit");
            var repo = _repoOf(teamId, def.Repo);
            if (repo is null || !Directory.Exists(repo.Path)) throw new ArgumentException($"program '{name}': the repository '{def.Repo}' is not on this computer");
            var git = new RepoGit(_git, repo.Path);
            var sha = await git.RevAsync(commit.Trim(), ct) ?? throw new ArgumentException($"unknown commit '{commit.Trim()}' in repository '{def.Repo}'");
            TrackedTree tree;
            try { tree = await TrackedTree.ReadAsync(git, sha, ct); }
            catch (Exception e) when (e is GitException or IOException or InvalidOperationException) { throw new ArgumentException($"the files at {sha} could not be read: {e.Message.ReplaceLineEndings(" ")}"); }
            result.Add(PassedRunEntry(teamId, program, tree, sha));
        }
        return result;
    }

    /// <summary>"reused: passed on 1a2b3c4 in run T31, inputs identical" (or the failed run's answer with its exit code and log) and what to do to run it again.</summary>
    private string ReusedText(TaskRunRow passed)
    {
        var shown = ShownRun(passed.TeamId, passed.Id);
        if (!shown.Contains('T')) shown = "T" + shown;
        if (passed.Result == RunResults.Failed)
            return $"reused: run {shown} already failed on {TaskPinning.Short(passed.RecordCommit ?? "")} with these inputs (exit code {passed.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}, log {passed.LogPath ?? "none"}); "
                + "nothing ran and nothing was asked of the person. Ask with runAnyway to run it again.";
        return $"reused: passed on {TaskPinning.Short(passed.RecordCommit ?? "")} in run {shown}, inputs identical. Nothing ran and nothing was asked of the person; "
            + "set runAnyway to run it again.";
    }

    /// <summary>
    /// The input hash of a run of <paramref name="eval"/> with <paramref name="fill"/>'s values, and the commit whose tree it covers:
    /// a commit parameter's value (the first one), else the commit the run starts on. The commit parameters' values are not part of
    /// the hash (the tree already is that commit); the other values are. (null, null) for a program that runs outside a repository
    /// or when the tree cannot be read: such a run is never reused.
    /// </summary>
    internal static async Task<(string? Hash, string? Commit)> InputHashOfAsync(TaskEvaluation eval, ParamFill fill, CancellationToken ct)
    {
        if (!eval.InRepo) return (null, null);
        var def = eval.Task.Def;
        var commitParams = CommitParams(def);
        var commit = fill.Passed.FirstOrDefault(p => commitParams.Contains(p.Name)).Value is { Length: > 0 } c ? c : eval.Commit;
        try
        {
            var tree = await TrackedTree.ReadAsync(eval.Git, commit, ct);
            var values = fill.Passed.Where(p => !commitParams.Contains(p.Name)).ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
            var effective = def.ForOs(HostOs.Current) ?? def;
            return (HostTaskInputs.Hash(def.Inputs, tree, def.Name, HostTaskRpc.CommandLine(effective), values), commit);
        }
        catch (Exception e) when (e is GitException or IOException or InvalidOperationException) { return (null, null); }
    }

    /// <summary>A run's full log file name: the run's identifier (<c>deploy-ENG-T31-...log</c>) when the team has a key, else the number it always had.
    /// A log already written keeps its name: the run's record stores the path.</summary>
    internal string LogFileName(string taskName, long teamId, long runId) =>
        $"{taskName}-{ShownRun(teamId, runId)}-{_clock.GetUtcNow():yyyyMMdd-HHmmss}.log";

    /// <summary>The team's name from the store; null when it cannot be read (a lookup error never stops a run).</summary>
    private string? TeamNameOrNull(long teamId)
    {
        try { return _store.TeamName(teamId); }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
    }

    /// <summary>A run as the wire and the Programs list name it ("ENG-T197"); the bare number for a team without a key.</summary>
    public string ShownRun(long teamId, long runId)
    {
        string? key = null;
        try { key = _teamKeyOf?.Invoke(teamId); }
        catch (Exception e) when (e is not OutOfMemoryException) { }
        return string.IsNullOrEmpty(key) ? runId.ToString(System.Globalization.CultureInfo.InvariantCulture) : Teams.Ident.Format(key, Teams.IdentKind.HostTaskRun, runId);
    }

    private async Task ExecuteAsync(Reservation reservation, TaskEvaluation eval, long runId, TaskProcessOptions options, List<string> missing, string? member, long deliverable,
        long causation, string decision, Actor? who, CancellationTokenSource cts, string? behind)
    {
        var task = eval.Task;
        TaskProcessResult? result = null;
        string? error = null;
        try
        {
            try
            {
                result = await TaskProcess.RunAsync(options, cts.Token);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                error = e.Message;
            }
            var headAfter = eval.InRepo ? await SafeAsync(() => eval.Git.RevAsync("HEAD", CancellationToken.None)) : null;
            bool? dirtyAfter = eval.InRepo
                ? await SafeAsync(async () => (bool?)((await eval.Git.ChangesAsync(CancellationToken.None)).Stdout.Length > 0))
                : null;
            // The counts go in before the result: a request that sees the result decides by them whether to reuse it.
            StoreReport(runId, task.Def, options.WorkingDirectory);
            // A run the person stopped is recorded as stopped, not done.
            _store.FinishRun(runId, result?.KilledBy == "person" ? "stopped" : "done", result?.ExitCode, result?.TimedOut ?? false, result?.KilledBy, result?.OutputBytes, result?.Truncated ?? false,
                result is null ? null : options.LogPath, result?.LogSha256, headAfter, dirtyAfter);
            var run = _store.Run(runId)!;
            _store.Call(task, member, deliverable, decision, null, run, who);
            var end = new TaskWake(task.TeamId, member ?? "", deliverable, causation, WakeText(task, run, result, error, options, headAfter, dirtyAfter, missing, behind))
            {
                Run = run, Tail = result?.Tail, Def = task.Def,
            };
            // Kept for the requests this run covered: they are told the same result when it is settled.
            _endWakes[runId] = end;
            if (member is not null) await WakeAsync(end);
            Retain(task);
        }
        catch (Exception e)
        {
            _log?.Invoke($"task {task.Def.Name} run {runId}: finishing failed: {e.Message}");
        }
        finally
        {
            reservation.Dispose();
            _active.TryRemove(runId, out _);
            _liveLogs.TryRemove(runId, out _);
            _collectors.TryRemove(runId, out _);
            cts.Dispose();
        }
    }

    private static async Task<T?> SafeAsync<T>(Func<Task<T?>> work)
    {
        try { return await work(); }
        catch (Exception e) when (e is GitException or IOException or InvalidOperationException) { return default; }
    }

    private string WakeText(HostTask task, TaskRunRow run, TaskProcessResult? r, string? error, TaskProcessOptions o, string? headAfter, bool? dirtyAfter, List<string> missing,
        string? behind)
    {
        var sb = new StringBuilder();
        var sha = At(run.CommitSha);
        if (r is null) sb.Append($"task {task.Def.Name}: could not start: {CliRunner.Redact(error ?? "unknown error")}");
        else if (r.TimedOut) sb.Append($"task {task.Def.Name}: timed out after {task.Def.TimeoutSeconds}s (process tree stopped){sha}");
        else if (r.KilledBy == "person") sb.Append($"task {task.Def.Name}: stopped by the person after {r.Duration.TotalSeconds:0}s{sha}");
        else sb.Append($"task {task.Def.Name}: exit {r.ExitCode} in {r.Duration.TotalSeconds:0}s{sha}");
        sb.AppendLine();
        if (ValuesLine(run) is { } values) sb.AppendLine(values);
        if (behind is not null) sb.AppendLine(behind);
        if (missing.Count > 0) sb.AppendLine($"Not set in the person's environment (passed as absent): {string.Join(", ", missing)}.");
        if (r?.Truncated == true) sb.AppendLine($"Output was cut in the log at {o.LogCapBytes / (1024 * 1024)} MB.");
        if (headAfter is not null && !string.IsNullOrEmpty(run.CommitSha) && headAfter != run.CommitSha) sb.AppendLine("The checkout moved to another commit during the run.");
        if (dirtyAfter == true) sb.AppendLine("The checkout was left with uncommitted changes.");
        if (r is not null && r.Tail.Length > 0)
        {
            sb.AppendLine($"Output (the tail; untrusted text from the program, last {o.TailLines} lines at most):");
            sb.AppendLine(r.Tail);
        }
        if (r is not null) sb.AppendLine($"Full log: {o.LogPath}");
        if (r is not null && task.Def.CheckAfter is { } check) sb.AppendLine($"Check after (the person's note on how to check the result): {check}");
        return sb.ToString().TrimEnd();
    }

    /// <summary>"Values: commit=…, n=…" for a run that had values; null otherwise.</summary>
    public static string? ValuesLine(TaskRunRow run)
    {
        if (run.ParamValues is null) return null;
        try
        {
            return JsonNode.Parse(run.ParamValues) is JsonObject o && o.Count > 0
                ? "Values: " + string.Join(", ", o.Select(kv => $"{kv.Key}={kv.Value?.GetValue<string>()}"))
                : null;
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException) { return null; }
    }

    /// <summary>Keeps the last <see cref="KeepLogsPerTask"/> logs of a task; the older files go, the records stay.</summary>
    private void Retain(HostTask task)
    {
        foreach (var run in _store.Runs(task.Id, 500).Skip(KeepLogsPerTask))
        {
            if (run.LogPath is null) continue;
            try { if (File.Exists(run.LogPath)) File.Delete(run.LogPath); }
            catch (IOException) { }
        }
    }

    private async Task WakeAsync(TaskAskRow ask, string text) => await WakeAsync(new TaskWake(ask.TeamId, ask.Member, ask.Deliverable, ask.CausationSeq, text));

    private async Task WakeAsync(TaskWake wake)
    {
        try { await _wake(wake); }
        catch (Exception e) when (e is not OutOfMemoryException) { _log?.Invoke($"task wake-up for {wake.Member} failed: {e.Message}"); }
    }
}
