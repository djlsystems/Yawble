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

    public static HostTaskDef Make(string name, string program, IEnumerable<string>? args = null, string repo = "main", string workdir = ".",
        int timeoutSeconds = 600, IEnumerable<string>? envNames = null, IEnumerable<string>? watch = null, string pinMode = PinModes.Files,
        bool commandLineOnly = false, IEnumerable<EnvBinding>? envFromConnections = null, string? description = null, string? checkAfter = null) =>
        new(name, repo, program, (args ?? []).ToArray(), workdir, timeoutSeconds, (envNames ?? []).ToArray(), (watch ?? []).ToArray(), pinMode, commandLineOnly)
        {
            EnvFromConnections = (envFromConnections ?? []).ToArray(),
            Description = description,
            CheckAfter = checkAfter,
        };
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
}

public sealed record ApprovalRow(long TaskId, string DefinitionHash, string FilesHash, string DefinitionJson, string FilesJson, string CommitSha,
    string? ApprovedBy, string? Via, string ApprovedAt);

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
}

/// <summary>A host task run running now (app.overview's hostTasks).</summary>
/// <param name="Team">The team's name; null when the team is gone.</param>
/// <param name="Script">The name of the script whose run waits on this task run; null when no script run waits on it.</param>
public sealed record RunningTaskRun(long RunId, string Task, long TeamId, string? Team, string StartedAt, string? Script);

/// <summary>A refusal before any ask: which precondition and what the person must fix.</summary>
public sealed record TaskRefusal(int Precondition, string Message);

/// <summary>
/// What a request, an approval or a Run now came to. <see cref="Queued"/>: allowed, and waiting for the run ahead of it
/// on the same task or checkout to end; it starts by itself (<see cref="TaskRequestResult.RunId"/> is the queued run).
/// </summary>
public enum RequestKind { Refused, Asked, AlreadyWaiting, Started, Queued }

public sealed record TaskRequestResult(RequestKind Kind, string Text, long? AskId = null, long? RunId = null, int? Precondition = null)
{
    /// <summary>
    /// For <see cref="RequestKind.Queued"/>: "Allowed: waits for run N (task) to finish" (<see cref="HostTaskService.WaitsText"/>), for
    /// building an agent's answer around it. Null otherwise. Never sent to the window: an approval's or Run now's
    /// <see cref="Text"/> already is these words.
    /// </summary>
    public string? Message { get; init; }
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
        if (string.IsNullOrWhiteSpace(d.Program)) throw new ArgumentException("which program?");
        if (d.TimeoutSeconds is < MinTimeoutSeconds or > MaxTimeoutSeconds)
            throw new ArgumentException($"the time limit is {MinTimeoutSeconds} to {MaxTimeoutSeconds} seconds; there is no 'no limit'");
        if (d.PinMode is not (PinModes.Files or PinModes.Commit)) throw new ArgumentException("pin mode is 'files' or 'commit'");
        if (d.Args.Any(a => a.Contains('\0') || a.Contains('\n') || a.Contains('\r'))) throw new ArgumentException("an argument holds a line break or a NUL");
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
            if (!long.TryParse(b.ConnectionId, out _)) throw new ArgumentException($"{b.Name}: which Connection?");
            if (string.IsNullOrWhiteSpace(b.Field)) throw new ArgumentException($"{b.Name}: which field of the Connection?");
        }
        if (d.Description is { Length: > MaxTextLength }) throw new ArgumentException($"the description is at most {MaxTextLength} characters");
        if (d.CheckAfter is { Length: > MaxTextLength }) throw new ArgumentException($"'check after' is at most {MaxTextLength} characters");
        if ((d.Description ?? "").Contains('\0') || (d.CheckAfter ?? "").Contains('\0')) throw new ArgumentException("the description or 'check after' holds a NUL");
        if (d.Folder is null && !IsInsideRelative(d.Workdir)) throw new ArgumentException("the working folder must be a relative path inside the repository");
        foreach (var w in d.Watch)
            if (!IsInsideRelative(w.Replace('*', 'x').Replace('?', 'x'))) throw new ArgumentException($"watch path '{w}' must be relative and inside the repository");
        var program = Path.GetFileNameWithoutExtension(d.Program.Replace('\\', '/').Split('/')[^1]);
        if (Shells.Contains(program) && d.Args.Any(IsInlineCommandFlag))
            throw new ArgumentException("a shell with an inline command is not allowed (it could not be pinned): put the commands in a script in the repository and run it with -File or by path");
    }

    /// <summary>The variables the runtime sets for every task child (<see cref="TaskProcess.BasicEnvironment"/>, TERM, CI, NO_COLOR): a binding cannot replace one.</summary>
    public static bool IsRuntimeName(string name) =>
        TaskProcess.BasicEnvironment.Contains(name, StringComparer.OrdinalIgnoreCase) || TaskProcess.RuntimeSet.Contains(name, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The checks that need the Connections: each binding's Connection exists and the field is one of its secret fields that holds a
    /// value (<see cref="Connections.ConnectionService.Secrets"/>). Sets each binding's ConnectionName from the Connection.
    /// </summary>
    public static HostTaskDef ValidateBindings(HostTaskDef d, Connections.ConnectionService? connections)
    {
        if (d.EnvFromConnections.Count == 0) return d;
        if (connections is null) throw new ArgumentException("Connections are not available on this computer, so no variable can come from one");
        var named = new List<EnvBinding>();
        foreach (var b in d.EnvFromConnections)
        {
            var id = long.Parse(b.ConnectionId, System.Globalization.CultureInfo.InvariantCulture);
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
