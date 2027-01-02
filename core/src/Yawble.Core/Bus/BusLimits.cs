using System.Globalization;
using System.Text.Json.Nodes;

namespace Yawble.Core.Bus;

/// <summary>
/// What one agent may send through its run's bus tools: how long each stored text may be, and how many writes a member
/// may make in a short and in a longer time. A call over a limit is refused as a tool error that says the limit, what
/// was sent and what to do instead, and stores nothing. The limits are far above what a working team sends; they stop
/// an agent caught in a loop from filling the database. They bind agents only: the person at the window, the Concierge
/// and the app's own messages do not come through the bus tools.
/// </summary>
public static class BusLimits
{
    // ------------------------------------------------------------------ text sizes, in characters

    /// <summary>tell: the instruction to another member.</summary>
    public const int InstructionChars = 50_000;

    /// <summary>progress: the status line shown on the member's card.</summary>
    public const int StatusChars = 4_000;

    /// <summary>handback, blocked and deliverable_complete: the report (delivered, reason).</summary>
    public const int ReportChars = 50_000;

    /// <summary>needs_decision: the question, and the details under the summary.</summary>
    public const int DecisionTextChars = 20_000;

    /// <summary>needs_decision: the options, measured as the JSON the agent sent.</summary>
    public const int DecisionOptionsChars = 10_000;

    /// <summary>A text that is one line or a short paragraph: a decision's summary and reason, a request's reason, a script proposal's trigger.</summary>
    public const int ShortTextChars = 2_000;

    /// <summary>A name or a word: a member, a role, an agent, a tool, a host, a lane, a backlog item's label, a script.</summary>
    public const int NameChars = 300;

    /// <summary>request_host's hosts and board plan / edit's hosts: a list of host names, measured as the JSON sent (50 names of up to 300 characters).</summary>
    public const int HostListChars = 16_000;

    /// <summary>request_folder: the folder's path.</summary>
    public const int PathChars = 2_000;

    /// <summary>board plan / edit and backlog add: the title.</summary>
    public const int TitleChars = 500;

    /// <summary>board plan / edit: the card's description.</summary>
    public const int CardBodyChars = 50_000;

    /// <summary>board comment: the comment; board move: the note.</summary>
    public const int CardCommentChars = 20_000;

    /// <summary>backlog add: the item's text.</summary>
    public const int BacklogBodyChars = 100_000;

    /// <summary>wake_me: the note the member is woken with.</summary>
    public const int WakeNoteChars = 5_000;

    /// <summary>script_run: the input, measured as the JSON the agent sent.</summary>
    public const int ScriptInputChars = 100_000;

    /// <summary>An integration's tool (a command line, an API, an MCP server, a website, a program on the computer): all its arguments, as JSON.</summary>
    public const int IntegrationArgumentsChars = 100_000;

    // ------------------------------------------------------------------ write rate, per member

    /// <summary>The most bus writes one member makes in <see cref="ShortWindow"/> (a minute, as the refusal says).</summary>
    public const int WritesPerShortWindow = 200;

    /// <summary>The most bus writes one member makes in <see cref="LongWindow"/>.</summary>
    public const int WritesPerLongWindow = 600;

    public static readonly TimeSpan ShortWindow = TimeSpan.FromMinutes(1);

    public static readonly TimeSpan LongWindow = TimeSpan.FromMinutes(10);

    /// <summary>A member refused for its write rate this many times in one run gets one line in the audit log.</summary>
    public const int RateRefusalsBeforeAudit = 3;

    // ------------------------------------------------------------------ the team's documents folder

    /// <summary>
    /// The team's documents folder is written by the agents as plain files, not through a bus tool, so nothing can be
    /// refused before a write. Its size is looked at when a member of the team writes to the bus, at most once in
    /// <see cref="DocumentsCheckEvery"/>; a folder over one of these gets one line in the audit log.
    /// </summary>
    public const long DocumentsFolderBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>The most files in a team's documents folder before the audit line.</summary>
    public const int DocumentsFolderFiles = 10_000;

    /// <summary>The largest single file in a team's documents folder before the audit line.</summary>
    public const long DocumentFileBytes = 25L * 1024 * 1024;

    public static readonly TimeSpan DocumentsCheckEvery = TimeSpan.FromMinutes(1);

    /// <summary>The audit log's entries about these limits (audit_log.method).</summary>
    public const string RateAuditMethod = "bus.rateLimit", DocumentsAuditMethod = "bus.documentsLimit";

    /// <summary>Each bus tool's stored arguments and the most characters each may hold. A tool that is not here stores no text of the agent's, or bounds it itself.</summary>
    private static readonly Dictionary<string, (string Arg, int Max)[]> TextLimits = new(StringComparer.Ordinal)
    {
        ["tell"] = [("member", NameChars), ("instruction", InstructionChars)],
        ["progress"] = [("status", StatusChars)],
        ["handback"] = [("delivered", ReportChars)],
        ["blocked"] = [("reason", ReportChars)],
        ["deliverable_complete"] = [("delivered", ReportChars), ("personSaid", ShortTextChars)],
        ["needs_decision"] = [("question", DecisionTextChars), ("details", DecisionTextChars), ("summary", ShortTextChars), ("reason", ShortTextChars),
            ("kind", NameChars), ("options", DecisionOptionsChars)],
        ["board"] = [("title", TitleChars), ("body", CardBodyChars), ("text", CardCommentChars), ("note", CardCommentChars), ("item", NameChars), ("lane", NameChars),
            ("hosts", HostListChars)],
        ["backlog"] = [("title", TitleChars), ("body", BacklogBodyChars), ("item", NameChars)],
        ["hire"] = [("name", NameChars), ("role", NameChars), ("cli", NameChars), ("job", ShortTextChars)],
        ["wake_me"] = [("note", WakeNoteChars)],
        ["request_host"] = [("host", NameChars), ("hosts", HostListChars), ("reason", ShortTextChars)],
        ["request_tool"] = [("tool", NameChars), ("reason", ShortTextChars)],
        ["request_folder"] = [("path", PathChars), ("access", NameChars), ("reason", ShortTextChars), ("member", NameChars)],
        ["script_run"] = [("name", NameChars), ("input", ScriptInputChars)],
        ["team_lessons_topic_write"] = [("topic", NameChars), ("about", ShortTextChars)],
        ["script_propose"] = [("trigger", ShortTextChars)],
    };

    /// <summary>The bus tools that store something, whatever their arguments. board and backlog write with some actions only; an integration's tool always counts.</summary>
    private static readonly HashSet<string> WriteTools = new(StringComparer.Ordinal)
    {
        "tell", "progress", "handback", "blocked", "needs_decision", "deliverable_complete", "hire", "wake_me", "request_host", "request_tool",
        "request_folder", "team_retros_write", "team_lessons_topic_write", "script_run", "script_propose",
    };

    /// <summary>
    /// Whether a call stores something, and so counts against the member's write rate. Reads never count: status, hiring,
    /// skills, repo, the deliverable's thread and digest, scripts_list, script_result, the board and backlog shown, an
    /// integration's command list. The heavy-work lease stores no text and is not counted.
    /// </summary>
    public static bool IsWrite(string tool, JsonObject args, bool integration) => tool switch
    {
        "board" => Text(args["action"]) is "plan" or "edit" or "move" or "comment",
        "backlog" => Text(args["action"]) == "add",
        "person_needs" => Text(args["action"]) != "show",
        _ when integration => tool != "cli_commands",
        _ => WriteTools.Contains(tool),
    };

    /// <summary>The refusal for the first argument of <paramref name="tool"/> that is over its limit; null when every one fits.</summary>
    public static BusRefusal? TooLong(string tool, JsonObject args, bool integration)
    {
        if (integration)
        {
            var sent = args.ToJsonString().Length;
            return sent <= IntegrationArgumentsChars ? null
                : new BusRefusal("too_long", $"{tool}'s arguments are {N(sent)} characters; the limit is {N(IntegrationArgumentsChars)}. Nothing ran. " +
                                             "Send less in one call: keep long content in a file and pass what the call needs, or split the work into several calls.");
        }
        if (!TextLimits.TryGetValue(tool, out var limits)) return null;
        foreach (var (arg, max) in limits)
        {
            var sent = Length(args[arg]);
            if (sent > max)
                return new BusRefusal("too_long", $"{tool}'s {arg} is {N(sent)} characters; the limit is {N(max)}. Nothing was stored. " +
                                                  "Shorten it, or write the long part to a file in the team's documents folder (YAWBLE_TEAM_DOCS) and name that file here.");
        }
        return null;
    }

    /// <summary>The refusal a member over its write rate reads.</summary>
    public static BusRefusal TooFast(RateRefusal r) =>
        new("too_fast", $"the bus write rate limit is reached: you made {N(r.Count)} bus writes in the last {Words(r.Window)}; the limit is {N(WritesPerShortWindow)} a minute and " +
                        $"{N(WritesPerLongWindow)} in {Words(LongWindow)}. Nothing was stored. Slow down: do the work, report once when something changes, " +
                        $"and end your turn when you are done or stuck. The bus takes your next write in about {N((int)Math.Ceiling(r.RetryAfter.TotalSeconds))} seconds.");

    /// <summary>A size as a person reads it: "2.5 GB", "25 MB", "512 KB".</summary>
    public static string Size(long bytes) =>
        bytes >= 1L << 30 ? (bytes / (double)(1L << 30)).ToString("0.#", CultureInfo.InvariantCulture) + " GB"
        : bytes >= 1L << 20 ? (bytes / (double)(1L << 20)).ToString("0.#", CultureInfo.InvariantCulture) + " MB"
        : (bytes / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + " KB";

    internal static string N(long n) => n.ToString("N0", CultureInfo.InvariantCulture);

    private static string Words(TimeSpan window) => window.TotalMinutes <= 1 ? "minute" : $"{window.TotalMinutes:0} minutes";

    private static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>An argument's length: a text's characters; anything else (a list, an object, a number) as the JSON it is.</summary>
    private static int Length(JsonNode? node) => node is null ? 0 : Text(node) is { } s ? s.Length : node.ToJsonString().Length;
}

/// <summary>
/// A write refused for its rate: how many writes the member made in <paramref name="Window"/>, when the next one is
/// taken, and whether this refusal is the one the audit log gets a line for.
/// </summary>
public sealed record RateRefusal(int Count, TimeSpan Window, TimeSpan RetryAfter, bool Report);

/// <summary>
/// Counts each member's bus writes over <see cref="BusLimits.ShortWindow"/> and <see cref="BusLimits.LongWindow"/>
/// (the times of its last writes, in memory, as elapsed time: a clock change refuses nobody). A write is admitted while both windows hold fewer than their limit;
/// a refused write is not counted, so a member that waits is admitted again as its earlier writes leave the window.
/// </summary>
public sealed class BusWriteLimiter(TimeProvider clock)
{
    private sealed class MemberWrites
    {
        public Queue<long> Times { get; } = new();
        public long RunId { get; set; }
        public int Refusals { get; set; }
    }

    private readonly Lock _lock = new();
    private readonly Dictionary<long, MemberWrites> _members = [];

    /// <summary>Counts a write of <paramref name="memberId"/> in <paramref name="runId"/> and returns null, or returns why it is refused.</summary>
    public RateRefusal? Admit(long memberId, long runId)
    {
        var now = clock.GetTimestamp();
        TimeSpan Age(long t) => clock.GetElapsedTime(t, now);
        lock (_lock)
        {
            if (!_members.TryGetValue(memberId, out var m)) _members[memberId] = m = new MemberWrites { RunId = runId };
            if (m.RunId != runId)
            {
                m.RunId = runId;
                m.Refusals = 0;
            }
            while (m.Times.Count > 0 && Age(m.Times.Peek()) >= BusLimits.LongWindow) m.Times.Dequeue();
            var inShort = m.Times.Count(t => Age(t) < BusLimits.ShortWindow);
            RateRefusal? refusal = null;
            if (m.Times.Count >= BusLimits.WritesPerLongWindow)
                refusal = new RateRefusal(m.Times.Count, BusLimits.LongWindow, BusLimits.LongWindow - Age(m.Times.Peek()), false);
            else if (inShort >= BusLimits.WritesPerShortWindow)
                refusal = new RateRefusal(inShort, BusLimits.ShortWindow, BusLimits.ShortWindow - Age(m.Times.First(t => Age(t) < BusLimits.ShortWindow)), false);
            if (refusal is null)
            {
                m.Times.Enqueue(now);
                return null;
            }
            return refusal with { Report = ++m.Refusals == BusLimits.RateRefusalsBeforeAudit };
        }
    }
}

public sealed partial class BusEngine
{
    /// <summary>The limits as they are applied to a run's bus tool calls.</summary>
    private readonly AgentCallLimits _callLimits;

    /// <summary>
    /// Checks an agent's bus tool call against <see cref="BusLimits"/> before anything runs (<see cref="AgentCallLimits.CheckAgentCall"/>).
    /// Throws the refusal the agent reads.
    /// </summary>
    internal void CheckAgentCall(RunContext run, string tool, JsonObject args) => _callLimits.CheckAgentCall(run, tool, args);

    /// <summary>Where a runaway member is made visible to the person (set by the app); null: nothing is recorded.</summary>
    public Provenance.AuditLog? Audit { get; set; }

    /// <summary>The teams this computer moved to another one: team uid to that computer's name and the package's code (set by the host; null: none).</summary>
    public Func<IReadOnlyDictionary<string, Teams.MovedTo>>? MovedAway { get; set; }

    /// <summary>The moves of this computer's teams to another one, for the key codes the window shows (set by the host; null: none).</summary>
    public Teams.TeamMoveSource? MovesOut { get; set; }
}

/// <summary>
/// The limits as they are applied to a run's bus tool calls: each member's write rate, and each team's documents
/// folder, measured at most once in <see cref="BusLimits.DocumentsCheckEvery"/>. It keeps its own state under its own
/// locks and never takes the bus gate: the gateway calls it on the tool call's thread, before the tool runs.
/// </summary>
internal sealed class AgentCallLimits
{
    private readonly TimeProvider _clock;
    private readonly Teams.TeamRepos? _repos;
    private readonly Func<Integrations.IntegrationService?> _integrations;
    private readonly Func<Provenance.AuditLog?> _audit;

    /// <param name="clock">The bus clock.</param>
    /// <param name="repos">The team repositories, for the documents folders; null in a core without an app data folder.</param>
    /// <param name="integrations">The person's integrations as they are wired now; null when not wired.</param>
    /// <param name="audit">Where a runaway member is made visible to the person, as it is set now; null: nothing is recorded.</param>
    public AgentCallLimits(TimeProvider clock, Teams.TeamRepos? repos, Func<Integrations.IntegrationService?> integrations, Func<Provenance.AuditLog?> audit)
    {
        _clock = clock;
        _repos = repos;
        _integrations = integrations;
        _audit = audit;
    }

    private Teams.TeamRepos? Repos => _repos;

    private Integrations.IntegrationService? Integrations => _integrations();

    private Provenance.AuditLog? Audit => _audit();

    private BusWriteLimiter? _writeLimiter;
    private readonly Lock _documentsLock = new();

    /// <summary>Per team: when its documents folder was last measured, and whether it was over a limit then.</summary>
    private readonly Dictionary<long, (DateTimeOffset At, bool Over)> _documentsSeen = [];

    /// <summary>
    /// Checks an agent's bus tool call against <see cref="BusLimits"/> before anything runs: the size of each stored
    /// argument, then, for a call that stores something, the member's write rate. Throws the refusal the agent reads.
    /// </summary>
    internal void CheckAgentCall(RunContext run, string tool, JsonObject args)
    {
        var integration = !Gateway.McpBusServer.ToolNames.Contains(tool) && Integrations?.IsTool(tool) == true;
        if (BusLimits.TooLong(tool, args, integration) is { } tooLong) throw tooLong;
        if (!BusLimits.IsWrite(tool, args, integration)) return;
        var limiter = LazyInitializer.EnsureInitialized(ref _writeLimiter, () => new BusWriteLimiter(_clock));
        if (limiter.Admit(run.Member.Id, run.RunId) is { } refused)
        {
            if (refused.Report)
                Audit?.Record(new Provenance.Actor(Provenance.Actor.Agent, run.Member.Qualified), BusLimits.RateAuditMethod,
                    new JsonObject { ["member"] = run.Member.Qualified, ["deliverable"] = run.Deliverable },
                    $"refused: {BusLimits.RateRefusalsBeforeAudit} times in run {run.RunId} for writing to the bus too fast " +
                    $"(the limit is {BusLimits.N(BusLimits.WritesPerShortWindow)} writes a minute and {BusLimits.N(BusLimits.WritesPerLongWindow)} in 10 minutes); " +
                    "later refusals in this run are not listed");
            throw BusLimits.TooFast(refused);
        }
        WatchDocuments(run.Member);
    }

    /// <summary>
    /// Measures the team's documents folder, at most once in <see cref="BusLimits.DocumentsCheckEvery"/>, and records one
    /// audit line when it goes over a limit (again only after it was under one in between).
    /// </summary>
    private void WatchDocuments(MemberRef member)
    {
        if (Repos is not { } repos || Audit is not { } audit) return;
        var now = _clock.GetUtcNow();
        bool before;
        lock (_documentsLock)
        {
            if (_documentsSeen.TryGetValue(member.TeamId, out var seen) && now - seen.At < BusLimits.DocumentsCheckEvery) return;
            before = seen.Over;
            _documentsSeen[member.TeamId] = (now, before);
        }
        var usage = DocumentsUsage.Measure(Path.Combine(repos.TeamRoot(member.Team), Teams.TeamDocuments.Folder));
        lock (_documentsLock) _documentsSeen[member.TeamId] = (now, usage.Over);
        if (usage.Over && !before)
            audit.Record(new Provenance.Actor(Provenance.Actor.Host, null), BusLimits.DocumentsAuditMethod, new JsonObject { ["team"] = member.Team }, "over the limit: " + usage.Describe());
    }
}

/// <summary>
/// What a team's documents folder holds, counted without following links. The count stops once the folder is over
/// <see cref="BusLimits.DocumentsFolderFiles"/>, so a folder with very many files is not walked to its end.
/// </summary>
public sealed record DocumentsUsage(long Bytes, int Files, long LargestFile)
{
    public bool Over => Bytes > BusLimits.DocumentsFolderBytes || Files > BusLimits.DocumentsFolderFiles || LargestFile > BusLimits.DocumentFileBytes;

    public static DocumentsUsage Measure(string folder)
    {
        long bytes = 0, largest = 0;
        var files = 0;
        if (!Directory.Exists(folder)) return new DocumentsUsage(0, 0, 0);
        try
        {
            foreach (var f in Ops.FolderWalk.Files(folder))
            {
                long length;
                try { length = f.Length; }
                catch (IOException) { continue; } // deleted while the folder is walked
                bytes += length;
                largest = Math.Max(largest, length);
                if (++files > BusLimits.DocumentsFolderFiles) break;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return new DocumentsUsage(bytes, files, largest);
    }

    /// <summary>The folder against its limits, in one sentence.</summary>
    public string Describe() =>
        $"the team's documents folder holds {(Files > BusLimits.DocumentsFolderFiles ? "more than " + BusLimits.N(BusLimits.DocumentsFolderFiles) : BusLimits.N(Files))} files, " +
        $"{BusLimits.Size(Bytes)}{(Files > BusLimits.DocumentsFolderFiles ? " counted" : "")}, the largest {BusLimits.Size(LargestFile)} " +
        $"(the limits are {BusLimits.N(BusLimits.DocumentsFolderFiles)} files, {BusLimits.Size(BusLimits.DocumentsFolderBytes)} and {BusLimits.Size(BusLimits.DocumentFileBytes)} a file)";
}
