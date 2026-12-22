using System.Text.RegularExpressions;

namespace Yawble.Core.Tasks;

public static class PinModes
{
    public const string Files = "files", Commit = "commit";
}

/// <summary>
/// One environment variable a host task takes from a Connection's secret field (JSON: name, connectionId, field, connectionName).
/// It names where the value is, never the value: the secret is read from the credential store when a run starts.
/// <see cref="ConnectionName"/> is for display (the ask, the Tasks panel); it is set from the Connection when the task is saved.
/// </summary>
public sealed record EnvBinding(string Name, string ConnectionId, string Field, string ConnectionName)
{
    /// <summary>"GH_TOKEN ← Connection 'GitHub release (Yawble)' (token)": what the person is shown, never a value.</summary>
    public string Shown => $"{Name} ← Connection '{ConnectionName}' ({Field})";

    /// <summary>
    /// Whether no Connection is chosen yet: the binding came from another computer (an import or a move), where a Connection's number means
    /// nothing, and waits for the person to link it. It reads nothing until then.
    /// </summary>
    public bool IsOpen => !long.TryParse(ConnectionId, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out _);

    /// <summary>What a refusal says about an open binding.</summary>
    public string OpenText => $"no Connection is chosen yet for it (it came from another computer): link '{ConnectionName}' to a Connection of this computer, or choose one in the program's settings";
}

/// <summary>
/// One program a team may have run on this computer: what the person set up by hand, or what the Concierge or the team's
/// Manager asked for and the person saw on the request before allowing it.
/// </summary>
public sealed record HostTaskDef(
    string Name, string Repo, string Program, IReadOnlyList<string> Args, string Workdir, int TimeoutSeconds,
    IReadOnlyList<string> EnvNames, IReadOnlyList<string> Watch, string PinMode = PinModes.Files, bool CommandLineOnly = false)
{
    /// <summary>Variables taken from Connections (JSON envFromConnections); empty by default.</summary>
    public IReadOnlyList<EnvBinding> EnvFromConnections { get; init; } = [];

    /// <summary>What the task is for, in the person's words (JSON description); null when not given. Not pinned: it runs nothing.</summary>
    public string? Description { get; init; }

    /// <summary>How to check the result after a run (JSON checkAfter: a health URL, a page); null when not given. Not pinned.</summary>
    public string? CheckAfter { get; init; }

    /// <summary>
    /// Where it runs when that is a folder of the team outside every repository: the folder's full path (JSON folder).
    /// Null: it runs in <see cref="Workdir"/> of the repository <see cref="Repo"/>.
    /// </summary>
    public string? Folder { get; init; }

    /// <summary>
    /// The checked parameters (JSON params); empty by default. Each has its place in <see cref="Args"/>: an argument that
    /// is exactly "{name}". A run gives a value for each, checked before anything runs (<see cref="TaskParams"/>), and the
    /// argument passed is the checked value. The parameters are part of the definition hash; the values are not, so one
    /// Always allow covers every value that passes.
    /// </summary>
    public IReadOnlyList<TaskParam> Params { get; init; } = [];

    /// <summary>
    /// Up to how many runs of this task start together (JSON runsAtOnce), 1 to <see cref="HostTaskRules.MaxRunsAtOnce"/>; 1 by
    /// default: one at a time. Not pinned: it changes how many run together, not what runs.
    /// </summary>
    public int RunsAtOnce { get; init; } = 1;

    /// <summary>
    /// The files of the repository the result depends on (JSON inputs): globs such as <c>shell/**</c> or <c>core/src/**</c>, a leading
    /// '!' excluding (<c>!**/*.md</c>). Empty by default: the whole tree. A run that passed on identical inputs is reused
    /// (<see cref="HostTaskInputs"/>). Not pinned: it decides only whether an earlier result still holds, never what runs.
    /// </summary>
    public IReadOnlyList<string> Inputs { get; init; } = [];

    /// <summary>
    /// The programs (by name) whose pass on the same inputs this program may skip (JSON reusePassedOf), such as a release program
    /// that need not run the test suite again. When a run starts, the core looks up each one's passed run at the run's tested commit
    /// and gives the matches to the process in a file named by YAWBLE_PASSED_RUNS. Empty by default. Not pinned: it names which
    /// earlier results are shown to the program, never what runs.
    /// </summary>
    public IReadOnlyList<string> ReusePassedOf { get; init; } = [];

    /// <summary>
    /// The most runs of this program one deliverable may execute before the person is asked (JSON maxRunsPerDeliverable, 1 to
    /// <see cref="HostTaskRules.MaxRunsPerDeliverableLimit"/>); null: no cap. Answers by reuse are not counted. Not pinned: it
    /// decides whether to ask, never what runs.
    /// </summary>
    public int? MaxRunsPerDeliverable { get; init; }

    /// <summary>How long a run usually takes, in seconds (JSON usualDurationSec, 1 to <see cref="HostTaskRules.MaxUsualDurationSec"/>); null: unknown. Not pinned: shown to people and used for progress, never what runs.</summary>
    public int? UsualDurationSec { get; init; }

    /// <summary>The repository-relative file or glob the program writes its results to (JSON resultsFile, at most <see cref="HostTaskRules.MaxResultsFileLength"/> characters); null: none. Not pinned.</summary>
    public string? ResultsFile { get; init; }

    /// <summary>Whether the program prints <c>::yawble </c> progress lines (JSON printsProgress); null: unknown. Not pinned.</summary>
    public bool? PrintsProgress { get; init; }

    /// <summary>Free text on what the program's exit codes mean, such as "0 passed, 1 tests failed" (JSON exitCodes, at most <see cref="HostTaskRules.MaxExitCodesLength"/> characters); null: none. Not pinned.</summary>
    public string? ExitCodes { get; init; }

    /// <summary>
    /// A different command on some systems (JSON osCommands: windows, linux, macos), each a program and its arguments. Empty by
    /// default: the one command (<see cref="Program"/>, <see cref="Args"/>) runs everywhere. The whole set is part of the
    /// definition hash, so changing any system's command asks again.
    /// </summary>
    public IReadOnlyDictionary<string, OsCommand> OsCommands { get; init; } = new Dictionary<string, OsCommand>();

    /// <summary>
    /// The definition as it runs on <paramref name="os"/> (<see cref="HostOs"/>): that system's command when it has one, else the
    /// default command; null when it has neither (the task is not set up for that system).
    /// </summary>
    public HostTaskDef? ForOs(string os) =>
        OsCommands.TryGetValue(os, out var c) ? this with { Program = c.Program, Args = c.Args }
        : string.IsNullOrWhiteSpace(Program) ? null : this;

    /// <summary>The same entry apart from <see cref="RunsAtOnce"/>: a save that changes only that keeps the standing approval.</summary>
    public bool SameApartFromRunsAtOnce(HostTaskDef o) =>
        Name == o.Name && Repo == o.Repo && Program == o.Program && Args.SequenceEqual(o.Args) && Workdir == o.Workdir && TimeoutSeconds == o.TimeoutSeconds
        && OsCommands.Count == o.OsCommands.Count && OsCommands.All(kv => o.OsCommands.TryGetValue(kv.Key, out var x) && x.Program == kv.Value.Program && x.Args.SequenceEqual(kv.Value.Args))
        && EnvNames.SequenceEqual(o.EnvNames) && Watch.SequenceEqual(o.Watch) && PinMode == o.PinMode && CommandLineOnly == o.CommandLineOnly
        && EnvFromConnections.SequenceEqual(o.EnvFromConnections) && Description == o.Description && CheckAfter == o.CheckAfter && Folder == o.Folder
        && System.Text.Json.Nodes.JsonNode.DeepEquals(TaskParams.Json(Params), TaskParams.Json(o.Params));

    public static HostTaskDef Make(string name, string program, IEnumerable<string>? args = null, string repo = "main", string workdir = ".",
        int timeoutSeconds = 600, IEnumerable<string>? envNames = null, IEnumerable<string>? watch = null, string pinMode = PinModes.Files,
        bool commandLineOnly = false, IEnumerable<EnvBinding>? envFromConnections = null, string? description = null, string? checkAfter = null,
        IEnumerable<TaskParam>? parameters = null) =>
        new(name, repo, program, (args ?? []).ToArray(), workdir, timeoutSeconds, (envNames ?? []).ToArray(), (watch ?? []).ToArray(), pinMode, commandLineOnly)
        {
            EnvFromConnections = (envFromConnections ?? []).ToArray(),
            Description = description,
            CheckAfter = checkAfter,
            Params = (parameters ?? []).ToArray(),
        };
}

/// <summary>One system's command of a host task: a program and its arguments as a list (never a shell line).</summary>
public sealed record OsCommand(string Program, IReadOnlyList<string> Args);

/// <summary>The systems a host task can have its own command for, and the one this computer is.</summary>
public static class HostOs
{
    public const string Windows = "windows", Linux = "linux", MacOs = "macos";

    public static readonly IReadOnlyList<string> All = [Windows, Linux, MacOs];

    public static string Current => OperatingSystem.IsWindows() ? Windows : OperatingSystem.IsMacOS() ? MacOs : Linux;

    /// <summary>"Windows", "Linux" or "macOS".</summary>
    public static string Label(string os) => os switch { Windows => "Windows", MacOs => "macOS", Linux => "Linux", _ => os };

    /// <summary>The refusal for a computer the task has no command for.</summary>
    public static string NotSetUp(string os) =>
        $"not set up for {Label(os)}: the task has no command for {Label(os)} and no default command. Add one in the task's editor (Different command on...).";
}

public static class ParamKinds
{
    /// <summary>A commit of the task's own repository: a sha, or a branch or tag of the team. Passed as the full sha.</summary>
    public const string Commit = "commit";

    /// <summary>A whole number within [min, max].</summary>
    public const string Int = "int";

    /// <summary>One of a fixed list of texts.</summary>
    public const string Choice = "choice";

    /// <summary>One or more test names joined by '|' (letters, digits, '_' and '.', each starting with a letter); max is the most names.</summary>
    public const string Names = "names";

    public static readonly IReadOnlyList<string> All = [Commit, Int, Choice, Names];

    /// <summary>The most names a names parameter takes when it has no max, and the limits of its max.</summary>
    public const int DefaultMaxNames = 50, MinMaxNames = 1, MaxMaxNames = 200;

    /// <summary>The most characters a names value has.</summary>
    public const int MaxNamesLength = 4000;
}

/// <summary>
/// One checked parameter of a host task (JSON: name, kind, min and max for an int, choices for a choice). There is no
/// free-text kind: every value that runs is one the check lets through.
/// </summary>
public sealed record TaskParam(string Name, string Kind)
{
    public long? Min { get; init; }
    public long? Max { get; init; }
    public IReadOnlyList<string> Choices { get; init; } = [];

    /// <summary>For a names parameter: the most names (its max, or the default 50).</summary>
    public long MaxNames => Max ?? ParamKinds.DefaultMaxNames;

    /// <summary>The argument that is this parameter's place: "{name}".</summary>
    public string Placeholder => "{" + Name + "}";

    /// <summary>What a value must be, in plain words ("a whole number from 1 to 10").</summary>
    public string Accepts => Kind switch
    {
        ParamKinds.Commit => "a commit of the task's repository: a sha of 7 to 40 hex characters, or a branch or tag of the team",
        ParamKinds.Int => $"a whole number from {Min?.ToString(System.Globalization.CultureInfo.InvariantCulture)} to {Max?.ToString(System.Globalization.CultureInfo.InvariantCulture)}",
        ParamKinds.Choice => $"one of: {string.Join(", ", Choices)}",
        ParamKinds.Names => $"one or more test names joined by |: letters, digits, _ and ., each starting with a letter; at most {MaxNames} names and {ParamKinds.MaxNamesLength} characters",
        _ => "nothing (an unknown kind)",
    };

    /// <summary>"name (what a value must be)".</summary>
    public string Shown => $"{Name} ({Accepts})";

    public static TaskParam Commit(string name) => new(name, ParamKinds.Commit);
    public static TaskParam Int(string name, long min, long max) => new(name, ParamKinds.Int) { Min = min, Max = max };
    public static TaskParam Choice(string name, params string[] choices) => new(name, ParamKinds.Choice) { Choices = choices };
    public static TaskParam Names(string name, long? max = null) => new(name, ParamKinds.Names) { Max = max };
}

public static class TaskOrigins
{
    public const string Person = "person", Request = "request";
}

public sealed record HostTask(long Id, long TeamId, HostTaskDef Def, string UpdatedAt, string? UpdatedBy)
{
    /// <summary>Who made the entry: the person by hand (<see cref="TaskOrigins.Person"/>) or a request (<see cref="TaskOrigins.Request"/>).</summary>
    public string Origin { get; init; } = TaskOrigins.Person;

    /// <summary>Who asked for it (a requester key such as "Team/Manager" or "_concierge/&lt;conversation&gt;"), for an entry a request made.</summary>
    public string? AskedBy { get; init; }

    /// <summary>The asker's sentence on why, for an entry a request made.</summary>
    public string? Reason { get; init; }

    /// <summary>False while a request's entry waits for the person's first answer: nothing is allowed yet.</summary>
    public bool Allowed { get; init; } = true;

    /// <summary>True when the person set the entry up, or allowed it, on this computer itself (not over the Cloud Link).</summary>
    public bool Confirmed { get; init; } = true;
}

/// <summary>
/// What the Concierge or a Manager asks to have run: a program and its arguments as a list (never a shell line), where
/// (a repository of the team and a folder inside it, or the full path of one of the team's folders), and one sentence on why.
/// </summary>
public sealed record ProgramRequest(string Program, IReadOnlyList<string> Args, string? Repo, string? Folder, string Reason)
{
    public string? Name { get; init; }
    public int? TimeoutSeconds { get; init; }

    /// <summary>A secret the program needs: the Connection (its name or number), the field, and the variable it arrives in. Never a value.</summary>
    public (string Connection, string Field, string Env)? Secret { get; init; }

    /// <summary>The program's checked parameters (each has its place in <see cref="Args"/> as "{name}").</summary>
    public IReadOnlyList<TaskParam> Params { get; init; } = [];

    /// <summary>The repository globs the program's result depends on (see <see cref="HostTaskDef.Inputs"/>); empty: the whole tree.</summary>
    public IReadOnlyList<string> Inputs { get; init; } = [];

    /// <summary>The programs whose pass the program may skip (see <see cref="HostTaskDef.ReusePassedOf"/>).</summary>
    public IReadOnlyList<string> ReusePassedOf { get; init; } = [];

    /// <summary>The cap on executed runs per deliverable (see <see cref="HostTaskDef.MaxRunsPerDeliverable"/>); null: none.</summary>
    public int? MaxRunsPerDeliverable { get; init; }

    /// <summary>How long a run usually takes, in seconds (see <see cref="HostTaskDef.UsualDurationSec"/>); null: unknown.</summary>
    public int? UsualDurationSec { get; init; }

    /// <summary>The repository-relative results file or glob (see <see cref="HostTaskDef.ResultsFile"/>); null: none.</summary>
    public string? ResultsFile { get; init; }

    /// <summary>Whether the program prints progress lines (see <see cref="HostTaskDef.PrintsProgress"/>); null: unknown.</summary>
    public bool? PrintsProgress { get; init; }

    /// <summary>What the exit codes mean (see <see cref="HostTaskDef.ExitCodes"/>); null: none.</summary>
    public string? ExitCodes { get; init; }

    /// <summary>The values for this run, by parameter name (null: none given).</summary>
    public IReadOnlyDictionary<string, string>? Values { get; init; }
}

public sealed record ApprovalRow(long TaskId, string DefinitionHash, string FilesHash, string DefinitionJson, string FilesJson, string CommitSha,
    string? ApprovedBy, string? Via, string ApprovedAt)
{
    /// <summary>Set for an approval carried from another computer, until it matched what runs here (<see cref="CarriedPin"/>).</summary>
    public string? CarriedJson { get; init; }

    public CarriedPin? Carried => CarriedJson is null ? null : CarriedPin.Parse(CarriedJson);
}

public sealed record TaskRunRow(long Id, long? TaskId, long TeamId, string TaskName, string State, string StartedAt, string? EndedAt, string? CommitSha,
    string? HeadAfter, string? DefinitionHash, string? FilesHash, string? ProgramResolved, int? ExitCode, bool TimedOut, string? KilledBy, long? OutputBytes,
    bool Truncated, string? LogPath, string? LogSha256, bool? DirtyAfter, long? AskId, string? RequestedBy, string? MissingEnv)
{
    /// <summary>For a 'queued' run: the run it waits for (the one ahead of it). Null otherwise.</summary>
    public long? WaitsForRunId { get; init; }

    /// <summary>The task name of <see cref="WaitsForRunId"/>.</summary>
    public string? WaitsForTaskName { get; init; }

    /// <summary>Why a run never ran: a 'not-run' run's reason, or a queued run's refusal when its turn came. Null otherwise.</summary>
    public string? NotRunReason { get; init; }

    /// <summary>Where the asker is woken (its deliverable and causation), kept so a queued run's asker is told after a restart too.</summary>
    public long? Deliverable { get; init; }
    public long? CausationSeq { get; init; }

    /// <summary>The run's parameter values as passed to the program, as JSON {name: value} (a commit is its full sha). Null: the task has no parameters.</summary>
    public string? ParamValues { get; init; }

    /// <summary>
    /// A request that waits on another run instead of running itself: that run, and why (<see cref="CoverRelations"/>). Null for
    /// any other run, and once the request runs on its own.
    /// </summary>
    public long? CoveredByRunId { get; init; }
    public string? CoveredRelation { get; init; }

    /// <summary>For an 'ancestor' cover: this request's commit value and the covering run's (full shas). For 'same': the commit both share, or null.</summary>
    public string? CoveredCommit { get; init; }
    public string? CoveringCommit { get; init; }

    /// <summary>A request that was covered and runs on its own after all: "run 12 failed, so 1a2b3c4 runs on its own as run 10". Null otherwise.</summary>
    public string? CoverNote { get; init; }

    // The record a run that ended leaves (HostTaskStore.PassedRun and HostTaskStore.RunRecords read it).

    /// <summary>What the result depends on (<see cref="HostTaskInputs.Hash"/>); null when the run had no repository tree.</summary>
    public string? InputHash { get; init; }

    /// <summary>The commit whose tree <see cref="InputHash"/> covers: a commit parameter's value, else the commit the run started on.</summary>
    public string? TestedCommit { get; init; }

    /// <summary>"passed", "failed" or "stopped" (<see cref="RunResults"/>) once the run ended; null for a run that never ran or has not ended.</summary>
    public string? Result { get; init; }

    public long? DurationMs { get; init; }

    /// <summary>Counts and the failing test names, filled in later from a results file; null until then.</summary>
    public int? TestsPassed { get; init; }
    public int? TestsFailed { get; init; }
    public int? TestsSkipped { get; init; }
    public string? FailingTests { get; init; }

    /// <summary>True for a row written for a request answered with an earlier pass: nothing ran.</summary>
    public bool Reused { get; init; }

    /// <summary>For a reused row: the run whose pass it reused.</summary>
    public long? ReusedFrom { get; init; }

    /// <summary>The commit the record is about: the tested one, else the one the run started on.</summary>
    public string? RecordCommit => TestedCommit ?? CommitSha;
}

/// <summary>The result of a run that ended, as its record says it.</summary>
public static class RunResults
{
    public const string Passed = "passed", Failed = "failed", Stopped = "stopped";
}

/// <summary>Which run records <see cref="HostTaskStore.RunRecords"/> lists; every filter left null is not applied.</summary>
public sealed record RunRecordFilter(string? Program = null, long? TeamId = null, long? Deliverable = null, string? Commit = null, string? InputHash = null,
    DateTimeOffset? Since = null, string? Result = null);

/// <summary>Why a request waits on another run: <see cref="Same"/> task and values, or its commit is an <see cref="Ancestor"/> of that run's.</summary>
public static class CoverRelations
{
    public const string Same = "same", Ancestor = "ancestor";
}

/// <summary>A host task run running or queued now (app.overview's hostTasks).</summary>
/// <param name="Team">The team's name; null when the team is gone.</param>
/// <param name="StartedAt">When it started; for a queued run, when it was queued.</param>
/// <param name="Script">The name of the script whose run waits on this task run; null when no script run waits on it.</param>
public sealed record RunningTaskRun(long RunId, string Task, long TeamId, string? Team, string StartedAt, string? Script)
{
    /// <summary>running or queued.</summary>
    public string State { get; init; } = "running";

    /// <summary>Its parameter values as JSON {name: value}; null for a task without parameters.</summary>
    public string? Values { get; init; }

    /// <summary>Who asked ("Team/Member", "_concierge/…", "_companion/…"); null for the person's own run.</summary>
    public string? RequestedBy { get; init; }

    /// <summary>The deliverable it was asked in; null for none (the person's own run records 0, read as none).</summary>
    public long? Deliverable { get; init; }

    /// <summary>A queued run: the run ahead of it. Null for a running run.</summary>
    public long? WaitsFor { get; init; }

    /// <summary>A request waiting on another run instead of running itself: that run and why (<see cref="CoverRelations"/>), as on <see cref="TaskRunRow"/>. Null otherwise.</summary>
    public long? CoveredByRunId { get; init; }
    public string? CoveredRelation { get; init; }
    public string? CoveredCommit { get; init; }
    public string? CoveringCommit { get; init; }

    /// <summary>A request that was covered and runs on its own after all: why. Null otherwise.</summary>
    public string? CoverNote { get; init; }

    /// <summary>The member name when <see cref="RequestedBy"/> is a member of the run's team ("Team/Member"); null otherwise.</summary>
    public string? Member =>
        RequestedBy is { } r && Team is { } team && r.Length > team.Length + 1 && r.StartsWith(team + "/", StringComparison.OrdinalIgnoreCase) ? r[(team.Length + 1)..] : null;
}

/// <summary>The words for a host task run's state, shared by every screen and tool, and the failures a log shows.</summary>
public static class HostTaskRunText
{
    /// <summary>What an interrupted run says: the app or the computer stopped while it ran.</summary>
    public const string Interrupted = "interrupted (the app or computer stopped)";

    /// <summary>"running", "exit 1", "stopped by the person", "interrupted (the app or computer stopped)", …</summary>
    public static string Outcome(TaskRunRow r) => r.State switch
    {
        "running" => "running",
        "queued" when r.CoveredByRunId is { } by => $"queued: {HostTaskService.CoverText(by, r.CoveredRelation, r.CoveredCommit, r.CoveringCommit)}",
        "queued" => r.WaitsForRunId is { } ahead ? $"queued: {HostTaskService.WaitsText(ahead, r.WaitsForTaskName ?? "another task")}" : "queued",
        "not-run" => $"did not run ({r.NotRunReason ?? "it left the queue"})",
        "refused" => r.NotRunReason is { } why ? $"refused (nothing ran): {why}" : "refused (nothing ran)",
        "interrupted" => Interrupted,
        "stopped" => "stopped by the person",
        _ when r.TimedOut => "timed out (process tree stopped)",
        _ when r.KilledBy == "person" => "stopped by the person",
        _ when r.ExitCode is { } x => $"exit {x}",
        _ => "could not start",
    };

    /// <summary>"6m", "1h 05m", "40s": a host run's elapsed time as the status lines say it.</summary>
    public static string Elapsed(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        var h = (long)t.TotalHours;
        return h > 0 ? $"{h}h {t.Minutes:00}m" : t.Minutes > 0 ? $"{t.Minutes}m" : $"{t.Seconds}s";
    }

    /// <summary>"waiting on host run 59 (test-ref, 6m)".</summary>
    public static string WaitingLine(long runId, string task, TimeSpan elapsed) => $"waiting on host run {runId} ({task}, {Elapsed(elapsed)})";

    /// <summary>One line per run for a status text: "run 59 test-ref (commit=1a2b3c4) running 6m" / "run 60 build queued (waits for run 59)".</summary>
    /// <param name="show">A run's number as it is shown ("ENG-T197", as the wire and the Programs list name it); null shows the bare number.</param>
    /// <param name="coveredAskers">Who asked the requests this run covers; a running run's line lists them after its own requester.</param>
    public static string ActivityLine(RunningTaskRun r, DateTimeOffset now, Func<long, string>? show = null, IReadOnlyList<string>? coveredAskers = null)
    {
        show ??= id => id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var values = ValuesText(r.Values);
        var head = $"run {show(r.RunId)} {r.Task}{(values is null ? "" : $" ({values})")}";
        var started = ParseTime(r.StartedAt);
        if (r.State == "queued")
        {
            var why = r.CoveredByRunId is { } by
                ? $" {HostTaskService.CoverText(show(by), r.CoveredRelation, r.CoveredCommit, r.CoveringCommit)}"
                : r.WaitsFor is { } w ? $" queued (waits for run {show(w)})" : " queued";
            return $"{head}{why}{(started is { } q ? $", since {Concierge.ConciergeTime.Text(q)}" : "")}";
        }
        var others = (coveredAskers ?? []).Where(a => !string.Equals(a, r.RequestedBy, StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var asked = r.RequestedBy is { } who
            ? $", asked by {string.Join(", ", others.Prepend(who))}"
            : others.Count > 0 ? $", the person's own run, also asked by {string.Join(", ", others)}" : ", the person's own run";
        return $"{head} running{(started is { } s ? $" {Elapsed(now - s)}, started {Concierge.ConciergeTime.Text(s)}" : "")}{asked}";
    }

    /// <summary>"commit=1a2b3c4, n=3" (a commit shortened), or null without values.</summary>
    public static string? ValuesText(string? json)
    {
        if (HostTaskRpc.ValuesNode(json) is not { Count: > 0 } o) return null;
        return string.Join(", ", o.Select(kv =>
        {
            var v = kv.Value is System.Text.Json.Nodes.JsonValue jv && jv.TryGetValue<string>(out var s) ? s : kv.Value?.ToJsonString() ?? "";
            return $"{kv.Key}={(v.Length == 40 && v.All(Uri.IsHexDigit) ? v[..7] : v)}";
        }));
    }

    public static DateTimeOffset? ParseTime(string? at) =>
        at is not null && DateTimeOffset.TryParse(at, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    /// <summary>At most this many failures are listed.</summary>
    public const int MaxFailures = 100;

    private static readonly System.Text.RegularExpressions.Regex[] FailurePatterns =
    [
        // dotnet test: "  Failed Namespace.Class.Method [12 ms]"
        new(@"^\s*Failed\s+\S+", System.Text.RegularExpressions.RegexOptions.CultureInvariant),
        // dotnet / MSBuild: "Foo.cs(12,5): error CS1002: ; expected", "error MSB3073: ..."
        new(@"(^|:\s*)error\s+[A-Z]{2,}\d{3,}\s*:", System.Text.RegularExpressions.RegexOptions.CultureInvariant),
        // vitest / jest: " FAIL  tests/unit/x.test.ts > suite > test", " × test", " ✕ test", " ✗ test"
        new(@"^\s*(FAIL\s+\S|[×✕✗]\s+\S)", System.Text.RegularExpressions.RegexOptions.CultureInvariant),
        // jest: "  ● suite › test"
        new(@"^\s*●\s+.+›", System.Text.RegularExpressions.RegexOptions.CultureInvariant),
    ];

    /// <summary>
    /// The lines of <paramref name="log"/> a check recognises as a failure (dotnet "Failed &lt;name&gt;" and build errors,
    /// vitest/jest FAIL, ×, ●), in order, each text once, at most <see cref="MaxFailures"/>.
    /// </summary>
    public static IReadOnlyList<string> Failures(string log)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<string>();
        foreach (var raw in log.Replace("\r\n", "\n").Split('\n'))
        {
            var line = StripAnsi(raw).TrimEnd();
            if (line.Length == 0 || !FailurePatterns.Any(p => p.IsMatch(line))) continue;
            if (!seen.Add(line.Trim())) continue;
            list.Add(line.Trim());
            if (list.Count >= MaxFailures) break;
        }
        return list;
    }

    private static string StripAnsi(string s) => s.Contains('\u001b') ? System.Text.RegularExpressions.Regex.Replace(s, @"\u001b\[[0-9;?]*[A-Za-z]", "") : s;
}

/// <summary>A refusal before any ask: which precondition and what the person must fix.</summary>
public sealed record TaskRefusal(int Precondition, string Message);

/// <summary>
/// What a request, an approval or a Run now came to. <see cref="Queued"/>: allowed, and waiting for the run ahead of it
/// on the same task or checkout to end; it starts by itself (<see cref="TaskRequestResult.RunId"/> is the queued run).
/// </summary>
public enum RequestKind { Refused, Asked, AlreadyWaiting, Started, Queued, Reused }

public sealed record TaskRequestResult(RequestKind Kind, string Text, long? AskId = null, long? RunId = null, int? Precondition = null)
{
    /// <summary>
    /// For <see cref="RequestKind.Queued"/>: "Allowed: waits for run N (task) to finish" (<see cref="HostTaskService.WaitsText"/>), for
    /// building an agent's answer around it. Null otherwise. Never sent to the window: an approval's or Run now's
    /// <see cref="Text"/> already is these words.
    /// </summary>
    public string? Message { get; init; }

    /// <summary>
    /// For <see cref="RequestKind.Queued"/>: set when the request joined or was folded into another run instead of running itself
    /// ("joined run N (same task and values)", "covered by run N (a is an ancestor of b)"). Null otherwise.
    /// </summary>
    public string? Covered { get; init; }
}

/// <summary>The message that wakes the requesting agent once a task run, or an ask about it, is over.</summary>
public sealed record TaskWake(long TeamId, string Member, long Deliverable, long CausationSeq, string Text)
{
    /// <summary>The run that ended, when one ran to its end (null: nothing ran, or the ask was declined or went stale).</summary>
    public TaskRunRow? Run { get; init; }

    /// <summary>True when this says the person answered "Don't allow".</summary>
    public bool Declined { get; init; }

    /// <summary>
    /// True for a notice on the way, not an outcome: an allowed run was queued behind another, or a queued run started.
    /// The outcome follows in a later wake.
    /// </summary>
    public bool Progress { get; init; }

    /// <summary>The last lines of its output (already masked), when it ran.</summary>
    public string? Tail { get; init; }

    /// <summary>The task as it ran (its description and check-after), when it ran.</summary>
    public HostTaskDef? Def { get; init; }
}

/// <summary>Validation of a definition. Throws <see cref="ArgumentException"/> with the reason.</summary>
public static partial class HostTaskRules
{
    public const int MinTimeoutSeconds = 10, MaxTimeoutSeconds = 7200, MaxTextLength = 1000;

    /// <summary>A free-text field as stored: trimmed, and null when blank.</summary>
    public static string? Text(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,39}$")]
    private static partial Regex NameShape();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex EnvShape();

    /// <summary>Variables an app run or a sign-in lives in: a task can never be handed one, whatever the person types.</summary>
    private static readonly string[] CredentialPrefixes =
        ["YAWBLE_", "ANTHROPIC_", "OPENAI_", "XAI_", "GROK_", "GEMINI_", "GOOGLE_API", "COPILOT_", "CODEX_", "CLAUDE_CODE_", "HTTPS_PROXY", "HTTP_PROXY", "ALL_PROXY"];

    private static readonly HashSet<string> Shells = new(StringComparer.OrdinalIgnoreCase) { "cmd", "pwsh", "powershell", "bash", "sh", "zsh", "dash", "fish" };

    public static bool IsCredentialName(string name) =>
        CredentialPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    public static void Validate(HostTaskDef d)
    {
        if (!NameShape().IsMatch(d.Name)) throw new ArgumentException("the name is 1-40 characters of a-z, 0-9, '.', '_' or '-', starting with a letter or digit");
        if (d.Folder is null && string.IsNullOrWhiteSpace(d.Repo)) throw new ArgumentException("which repository?");
        if (d.Folder is not null)
        {
            if (!Path.IsPathFullyQualified(d.Folder)) throw new ArgumentException("the folder is a full path");
            if (d.PinMode != PinModes.Files) throw new ArgumentException("a program that runs outside a repository is pinned by its files");
            if (d.Watch.Count > 0) throw new ArgumentException("extra files to watch are files of a repository; this program runs outside one");
        }
        if (string.IsNullOrWhiteSpace(d.Program) && d.OsCommands.Count == 0) throw new ArgumentException("which program?");
        foreach (var (os, c) in d.OsCommands)
        {
            if (!HostOs.All.Contains(os)) throw new ArgumentException($"'{os}' is not a system: windows, linux or macos");
            if (string.IsNullOrWhiteSpace(c.Program)) throw new ArgumentException($"which program on {HostOs.Label(os)}?");
        }
        if (d.TimeoutSeconds is < MinTimeoutSeconds or > MaxTimeoutSeconds)
            throw new ArgumentException($"the time limit is {MinTimeoutSeconds} to {MaxTimeoutSeconds} seconds; there is no 'no limit'");
        if (d.PinMode is not (PinModes.Files or PinModes.Commit)) throw new ArgumentException("pin mode is 'files' or 'commit'");
        foreach (var n in d.EnvNames)
        {
            if (!EnvShape().IsMatch(n)) throw new ArgumentException($"'{n}' is not an environment variable name (names only, never values)");
            if (IsCredentialName(n)) throw new ArgumentException($"{n} is the app's own and can never be passed to a task");
        }
        var bound = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in d.EnvFromConnections)
        {
            if (!EnvShape().IsMatch(b.Name)) throw new ArgumentException($"'{b.Name}' is not an environment variable name");
            if (IsCredentialName(b.Name)) throw new ArgumentException($"{b.Name} is the app's own and can never be passed to a task");
            if (IsRuntimeName(b.Name)) throw new ArgumentException($"{b.Name} is set by the app for every task run; take another name for the Connection's value");
            if (d.EnvNames.Contains(b.Name, StringComparer.OrdinalIgnoreCase))
                throw new ArgumentException($"{b.Name} is already passed from the app's environment; a variable comes from one place only");
            if (!bound.Add(b.Name)) throw new ArgumentException($"{b.Name} is taken from a Connection twice");
            if (b.IsOpen) throw new ArgumentException(b.ConnectionId.Length == 0 && b.ConnectionName.Length > 0 ? $"{b.Name}: {b.OpenText}" : $"{b.Name}: which Connection?");
            if (string.IsNullOrWhiteSpace(b.Field)) throw new ArgumentException($"{b.Name}: which field of the Connection?");
        }
        if (d.Description is { Length: > MaxTextLength }) throw new ArgumentException($"the description is at most {MaxTextLength} characters");
        if (d.CheckAfter is { Length: > MaxTextLength }) throw new ArgumentException($"'check after' is at most {MaxTextLength} characters");
        if ((d.Description ?? "").Contains('\0') || (d.CheckAfter ?? "").Contains('\0')) throw new ArgumentException("the description or 'check after' holds a NUL");
        if (d.Folder is null && !IsInsideRelative(d.Workdir)) throw new ArgumentException("the working folder must be a relative path inside the repository");
        foreach (var w in d.Watch)
            if (!IsInsideRelative(w.Replace('*', 'x').Replace('?', 'x'))) throw new ArgumentException($"watch path '{w}' must be relative and inside the repository");
        if (!string.IsNullOrWhiteSpace(d.Program)) ValidateCommand(d);
        foreach (var (os, c) in d.OsCommands)
        {
            try { ValidateCommand(d with { Program = c.Program, Args = c.Args }); }
            catch (ArgumentException e) { throw new ArgumentException($"on {HostOs.Label(os)}: {e.Message}"); }
        }
        if (d.RunsAtOnce is < 1 or > MaxRunsAtOnce) throw new ArgumentException($"runs at once is a whole number from 1 to {MaxRunsAtOnce}");
        ValidateInputs(d.Inputs);
        ValidateProgramFields(d);
        ValidateReusePassedOf(d.ReusePassedOf, d.Name);
        if (d.MaxRunsPerDeliverable is < 1 or > MaxRunsPerDeliverableLimit) throw new ArgumentException($"maxRunsPerDeliverable is a whole number from 1 to {MaxRunsPerDeliverableLimit} (leave it out for no cap)");
    }

    public const int MaxRunsPerDeliverableLimit = 100;

    public const int MaxUsualDurationSec = 86400, MaxResultsFileLength = 200, MaxExitCodesLength = 500;

    /// <summary>The descriptive fields: a usual duration of 1 to a day, a results file that is relative and inside the repository, exit codes text.</summary>
    public static void ValidateProgramFields(HostTaskDef d)
    {
        if (d.UsualDurationSec is < 1 or > MaxUsualDurationSec) throw new ArgumentException($"usualDurationSec is a whole number of seconds from 1 to {MaxUsualDurationSec} (leave it out when unknown)");
        if (d.ResultsFile is { } f)
        {
            if (f.Trim().Length == 0) throw new ArgumentException("resultsFile is a repository-relative file or glob (leave it out for none)");
            if (f.Length > MaxResultsFileLength) throw new ArgumentException($"resultsFile is at most {MaxResultsFileLength} characters");
            if (f.Contains('\0') || f.Contains('\n') || f.Contains('\r') || f.Contains('\\')) throw new ArgumentException("resultsFile holds a backslash, a line break or a NUL: use '/' between folders");
            if (f.StartsWith('/') || (f.Length > 1 && f[1] == ':') || f.Split('/').Contains(".."))
                throw new ArgumentException("resultsFile must be relative and inside the repository");
        }
        if (d.ExitCodes is { } e)
        {
            if (e.Length > MaxExitCodesLength) throw new ArgumentException($"exitCodes is at most {MaxExitCodesLength} characters");
            if (e.Contains('\0')) throw new ArgumentException("exitCodes holds a NUL");
        }
    }

    public const int MaxReusePassedOf = 10;

    /// <summary>The programs a run may skip are named like programs, at most <see cref="MaxReusePassedOf"/>, each once, never the program itself.</summary>
    public static void ValidateReusePassedOf(IReadOnlyList<string> names, string self)
    {
        if (names.Count > MaxReusePassedOf) throw new ArgumentException($"reusePassedOf names at most {MaxReusePassedOf} programs");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var n in names)
        {
            if (!NameShape().IsMatch(n)) throw new ArgumentException($"reusePassedOf '{n}' is not a program name (1-40 characters of a-z, 0-9, '.', '_' or '-', starting with a letter or digit)");
            if (n == self) throw new ArgumentException("a program cannot skip its own earlier pass: reusePassedOf names other programs");
            if (!seen.Add(n)) throw new ArgumentException($"reusePassedOf names '{n}' twice");
        }
    }

    public const int MaxInputs = 50, MaxInputLength = 200;

    /// <summary>The inputs are repository-relative globs, each at most <see cref="MaxInputLength"/> characters, at most <see cref="MaxInputs"/> of them.</summary>
    public static void ValidateInputs(IReadOnlyList<string> inputs)
    {
        if (inputs.Count > MaxInputs) throw new ArgumentException($"inputs are at most {MaxInputs} globs");
        foreach (var raw in inputs)
        {
            var g = raw.StartsWith('!') ? raw[1..] : raw;
            if (g.Trim().Length == 0) throw new ArgumentException("an input is a glob of repository files such as shell/** (a leading ! excludes)");
            if (raw.Length > MaxInputLength) throw new ArgumentException($"an input is at most {MaxInputLength} characters");
            if (g.Contains('\0') || g.Contains('\n') || g.Contains('\r') || g.Contains('\\')) throw new ArgumentException($"input '{raw}' holds a backslash, a line break or a NUL: use '/' between folders");
            if (g.StartsWith('/') || (g.Length > 1 && g[1] == ':') || g.Split('/').Contains(".."))
                throw new ArgumentException($"input '{raw}' must be relative and inside the repository");
        }
    }

    /// <summary>The checks of one command (a program and its arguments) of the definition: lines, shells, parameter places.</summary>
    private static void ValidateCommand(HostTaskDef d)
    {
        if (d.Args.Any(a => a.Contains('\0') || a.Contains('\n') || a.Contains('\r'))) throw new ArgumentException("an argument holds a line break or a NUL");
        var program = Path.GetFileNameWithoutExtension(d.Program.Replace('\\', '/').Split('/')[^1]);
        if (Shells.Contains(program) && d.Args.Any(IsInlineCommandFlag))
            throw new ArgumentException("a shell with an inline command is not allowed (it could not be pinned): put the commands in a script in the repository and run it with -File or by path");
        ValidateParams(d);
    }

    /// <summary>The most runs of one task that start together.</summary>
    public const int MaxRunsAtOnce = 16;

    public const int MaxParamNameLength = 20, MaxChoices = 20, MaxChoiceLength = 200;

    [GeneratedRegex("^[a-z0-9_]{1,20}$")]
    private static partial Regex ParamNameShape();

    /// <summary>An argument shaped like a parameter's place: "{" a word "}" and nothing else.</summary>
    [GeneratedRegex(@"^\{[A-Za-z0-9_.-]+\}$")]
    private static partial Regex PlaceShape();

    /// <summary>
    /// The parameters: each named a-z0-9_ (1-20), of kind commit, int (with min and max) or choice (1-20 fixed texts, none
    /// starting with '-'), and each with exactly one place: an argument that is exactly "{name}", or "{name}" inside a longer
    /// argument ("sha={commit}"). An argument shaped "{x}" that names no parameter is refused, and so is a parameter's place in
    /// the program, the folder or the environment.
    /// </summary>
    private static void ValidateParams(HostTaskDef d)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in d.Params)
        {
            if (!ParamNameShape().IsMatch(p.Name))
                throw new ArgumentException($"a parameter's name is 1-{MaxParamNameLength} characters of a-z, 0-9 or '_'");
            if (!names.Add(p.Name)) throw new ArgumentException($"the parameter {p.Name} is declared twice");
            var choices = p.Choices ?? [];
            switch (p.Kind)
            {
                case ParamKinds.Commit:
                    if (p.Min is not null || p.Max is not null || choices.Count > 0)
                        throw new ArgumentException($"the parameter {p.Name}: only an int parameter has min and max, and only a choice parameter has choices");
                    if (d.Folder is not null)
                        throw new ArgumentException($"the parameter {p.Name}: a commit parameter needs a repository to check its commit in, and this program runs outside one");
                    break;
                case ParamKinds.Int:
                    if (p.Min is null || p.Max is null) throw new ArgumentException($"the parameter {p.Name}: an int parameter has a min and a max");
                    if (p.Min > p.Max) throw new ArgumentException($"the parameter {p.Name}: min is more than max");
                    if (choices.Count > 0) throw new ArgumentException($"the parameter {p.Name}: only a choice parameter has choices");
                    break;
                case ParamKinds.Choice:
                    if (p.Min is not null || p.Max is not null) throw new ArgumentException($"the parameter {p.Name}: only an int parameter has min and max");
                    if (choices.Count is 0 or > MaxChoices) throw new ArgumentException($"the parameter {p.Name}: a choice parameter has 1 to {MaxChoices} choices");
                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var c in choices)
                    {
                        if (string.IsNullOrEmpty(c) || c.Length > MaxChoiceLength)
                            throw new ArgumentException($"the parameter {p.Name}: a choice is 1 to {MaxChoiceLength} characters");
                        if (c.StartsWith('-')) throw new ArgumentException($"the parameter {p.Name}: a choice never starts with '-' (it could be read as an option)");
                        if (c.Any(char.IsControl)) throw new ArgumentException($"the parameter {p.Name}: a choice holds a control character");
                        if (!seen.Add(c)) throw new ArgumentException($"the parameter {p.Name}: the choice '{c}' is listed twice");
                    }
                    break;
                case ParamKinds.Names:
                    if (p.Min is not null || choices.Count > 0) throw new ArgumentException($"the parameter {p.Name}: a names parameter has only a max (the most names)");
                    if (p.Max is < ParamKinds.MinMaxNames or > ParamKinds.MaxMaxNames)
                        throw new ArgumentException($"the parameter {p.Name}: the max of a names parameter is {ParamKinds.MinMaxNames} to {ParamKinds.MaxMaxNames}");
                    break;
                default:
                    throw new ArgumentException($"the parameter {p.Name}: the kind is commit, int, choice or names (there is no free-text kind)");
            }
        }

        var uses = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var a in d.Args)
        {
            if (PlaceShape().IsMatch(a))
            {
                var name = a[1..^1];
                if (!names.Contains(name))
                    throw new ArgumentException($"the argument '{a}' is shaped like a parameter's place, but no parameter {name} is declared: declare it or change the argument");
                uses[name] = uses.GetValueOrDefault(name) + 1;
                continue;
            }
            // A place inside a longer argument ("sha={commit}") is filled in that one argument: the value is checked as its kind says
            // and never splits it, so it stays one argument.
            foreach (var p in d.Params)
            {
                var inside = CountOf(a, p.Placeholder);
                if (inside > 0) uses[p.Name] = uses.GetValueOrDefault(p.Name) + inside;
            }
        }
        foreach (var p in d.Params)
        {
            var n = uses.GetValueOrDefault(p.Name);
            if (n == 0) throw new ArgumentException($"the parameter {p.Name} is not used: put \"{p.Placeholder}\" as one of the arguments, or remove the parameter");
            if (n > 1) throw new ArgumentException($"the parameter {p.Name} has {n} places in the arguments; give it exactly one");
            if (d.Program.Contains(p.Placeholder, StringComparison.Ordinal) || d.Workdir.Contains(p.Placeholder, StringComparison.Ordinal)
                || (d.Folder ?? "").Contains(p.Placeholder, StringComparison.Ordinal)
                || d.EnvNames.Any(e => e.Contains(p.Placeholder, StringComparison.Ordinal)) || d.EnvFromConnections.Any(b => b.Name.Contains(p.Placeholder, StringComparison.Ordinal)))
                throw new ArgumentException($"the parameter {p.Name} goes only in the arguments, never in the program, the folder or the environment");
        }
    }

    /// <summary>How many times a parameter's place occurs in an argument.</summary>
    public static int CountOf(string argument, string place)
    {
        var n = 0;
        for (var i = argument.IndexOf(place, StringComparison.Ordinal); i >= 0; i = argument.IndexOf(place, i + place.Length, StringComparison.Ordinal)) n++;
        return n;
    }

    /// <summary>The variables the runtime sets for every task child (<see cref="TaskProcess.BasicEnvironment"/>, TERM, CI, NO_COLOR): a binding cannot replace one.</summary>
    public static bool IsRuntimeName(string name) =>
        TaskProcess.BasicEnvironment.Contains(name, StringComparer.OrdinalIgnoreCase) || TaskProcess.RuntimeSet.Contains(name, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The checks that need the Connections: each binding's Connection exists and the field is one of its secret fields that holds a
    /// value (<see cref="Connections.ConnectionService.Secrets"/>). Sets each binding's ConnectionName from the Connection. An open binding
    /// (<see cref="EnvBinding.IsOpen"/>) is refused with its reason, never an exception of another kind. <paramref name="only"/>: the bindings
    /// to check; the others are kept as they are, open or not.
    /// </summary>
    public static HostTaskDef ValidateBindings(HostTaskDef d, Connections.ConnectionService? connections, Func<EnvBinding, bool>? only = null)
    {
        if (d.EnvFromConnections.Count == 0) return d;
        if (connections is null) throw new ArgumentException("Connections are not available on this computer, so no variable can come from one");
        var named = new List<EnvBinding>();
        foreach (var b in d.EnvFromConnections)
        {
            if (only is not null && !only(b)) { named.Add(b); continue; }
            if (b.IsOpen) throw new ArgumentException($"{b.Name}: {b.OpenText}");
            var id = long.Parse(b.ConnectionId, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture);
            var brief = connections.Brief(id) ?? throw new ArgumentException($"{b.Name}: there is no Connection {b.ConnectionId}");
            IReadOnlyDictionary<string, string> secrets;
            try { secrets = connections.Secrets(id); }
            catch (Credentials.CredentialStoreException) { throw new ArgumentException($"{b.Name}: Connection '{brief.Name}' could not be read on this computer"); }
            if (!secrets.ContainsKey(b.Field))
                throw new ArgumentException($"{b.Name}: Connection '{brief.Name}' has no secret field '{b.Field}' with a value"
                    + (secrets.Count == 0 ? "" : $" (its secret fields: {string.Join(", ", secrets.Keys.Order(StringComparer.Ordinal))})"));
            // The id as one canonical string ("03" and "+3" are 3), so the hash, the in-use list and the refusals agree.
            named.Add(b with { ConnectionId = id.ToString(System.Globalization.CultureInfo.InvariantCulture), ConnectionName = brief.Name });
        }
        return d with { EnvFromConnections = named };
    }

    private static bool IsInlineCommandFlag(string a) =>
        a.Equals("-c", StringComparison.OrdinalIgnoreCase) || a.Equals("/c", StringComparison.OrdinalIgnoreCase) || a.Equals("/k", StringComparison.OrdinalIgnoreCase)
        || a.StartsWith("-command", StringComparison.OrdinalIgnoreCase) || a.StartsWith("-encodedcommand", StringComparison.OrdinalIgnoreCase)
        || a.Equals("-ec", StringComparison.OrdinalIgnoreCase) || a.Equals("-e", StringComparison.OrdinalIgnoreCase)
        || (a.StartsWith('-') && !a.StartsWith("--") && a.Length > 2 && a.Skip(1).All(char.IsLetter) && a.Contains('c') && a.Length <= 4);

    /// <summary>A relative path with no rooted part and no ".." segment.</summary>
    public static bool IsInsideRelative(string path)
    {
        if (path.Length == 0 || Path.IsPathRooted(path) || path.Contains(':')) return false;
        return !path.Replace('\\', '/').Split('/').Any(s => s == "..");
    }
}
