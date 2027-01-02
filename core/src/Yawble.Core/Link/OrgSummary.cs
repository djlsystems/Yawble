using System.Globalization;
using System.Text.Json.Nodes;

namespace Yawble.Core.Link;

// The facts org.summary is built from. Only what the app already tracks; by the person's rule there is no token,
// cost, usage, price or value figure anywhere in here, even though run records hold token counts.

/// <summary>This computer: its name, the name it has on the cloud site, the build, the OS, when the core started, and its run slots.</summary>
public sealed record OrgComputer(string Name, string? Label, string Version, string Platform, DateTimeOffset StartedAt, int SlotsUsed, int SlotsTotal, int QueuedRuns);

/// <summary>An agent that is running now: who, its role, what it is doing (its card, or its deliverable), since when.</summary>
public sealed record OrgRunningAgent(string Member, string Role, string? Doing, DateTimeOffset? Since);

/// <summary>One agent of a team, as the summary counts it: state running | idle | one of <see cref="Bus.WaitStates"/> (
/// queued, waits-for-run, held, pending; the agent card's state), whether its last run failed, and whether the person
/// stopped its last run (a stopped run is not a failure). <paramref name="WaitsFor"/>: with waits-for-run, the member
/// whose run must end first.</summary>
public sealed record OrgAgent(string Member, string Role, string State, bool LastRunFailed, string? Doing = null, DateTimeOffset? Since = null,
    bool LastRunStopped = false, string? WaitsFor = null, bool PausedForLimit = false, string? LimitResumesAt = null);

/// <summary>A team and its agents; <paramref name="DeliverableExpiryDays"/> is its setting (an open deliverable nobody works expires after it).
/// <paramref name="WaitingOnYou"/>: how many of its agents have an open needs_decision (TeamSummary.Waiting).
/// <paramref name="Scripts"/>: how many scripts the team has; a script's member is never among <paramref name="Agents"/>.</summary>
public sealed record OrgTeam(string Name, bool Paused, bool Archived, IReadOnlyList<OrgAgent> Agents,
    int DeliverableExpiryDays = Bus.BusEngine.DefaultDeliverableExpiryDays, int WaitingOnYou = 0, int Scripts = 0,
    string? Uid = null, string? Key = null);

/// <summary>
/// A deliverable. <paramref name="State"/> is one of <see cref="OrgSummary.DeliverableStates"/>; <paramref name="Item"/> is the
/// backlog item's label when the deliverable came from one. <paramref name="Time"/>: its overall time and where it went
/// as the wire contract's <c>time</c> as on the bus.deliverables item; null without a board. <paramref name="WorkKey"/>: its key
/// in stats.workSeries' rows, the same on every computer that holds it; null when no other computer can have it.
/// </summary>
public sealed record OrgDeliverable(long Id, string Team, string Title, string? Item, string? ItemTitle, string State, int CardsDone, int CardsTotal,
    DateTimeOffset StartedAt, DateTimeOffset LastActivity, string? Owner, DateTimeOffset? EndedAt = null, DateTimeOffset? ExpiredAt = null,
    DateTimeOffset? ExpiresAt = null, Board.TimeSummary? Time = null, string? WaitingFor = null, string? TeamKey = null,
    string? Status = null, string? WorkKey = null);

/// <summary>Something waiting for the person: <paramref name="Kind"/> is decision | toolCall | network | tool.</summary>
public sealed record OrgAsk(string Kind, string? Team, string Title);

/// <summary>A warning or error log entry: <paramref name="Level"/> is warning | error.</summary>
public sealed record OrgProblem(string Source, string? Team, string? Member, DateTimeOffset At, string Level, string Message);

/// <summary>Everything one snapshot is built from.</summary>
public sealed record OrgSummaryFacts(OrgComputer Computer, IReadOnlyList<OrgTeam> Teams, IReadOnlyList<OrgDeliverable> Deliverables,
    IReadOnlyList<OrgAsk> Asks, IReadOnlyList<OrgProblem> Problems);

/// <summary>Where the facts come from: the bus, the board, the asks and the logs in the app; fakes in the tests.</summary>
public interface IOrgSummarySource
{
    Task<OrgSummaryFacts> ReadAsync(CancellationToken ct);
}

/// <summary>
/// org.summary's snapshot, contract version 2 (docs/cloud-link.md): one JSON object with summaryVersion, at, and the
/// sections computer, teams, deliverables, needsYou and problems. The builder applies the contract's windows (deliverables:
/// open, or ended in the last 24 h; problems: the last 20 of the last hour) and redacts every free text the way the
/// Cloud Link's other reads do.
/// </summary>
public static class OrgSummary
{
    public const int Version = 2;

    /// <summary>The snapshot's sections, in order: a change push names the ones that changed.</summary>
    public static readonly IReadOnlyList<string> Sections = ["computer", "teams", "deliverables", "needsYou", "problems"];

    public const string Running = "running", WaitingOnPerson = "waitingOnPerson", Blocked = "blocked", NobodyWorking = "nobodyWorking",
        Completed = "completed", Failed = "failed", Closed = "closed", Expired = "expired",
        // Open, no run on it, and work about to go on: a delivery waiting (a run slot, a member's run to end, the team
        // paused), the heavy-work lease or a wake-up; waitingFor says which (the Deliverables page's Waiting).
        WaitingOnWork = "waitingOnWork";

    /// <summary>Every deliverable state. Only completed, closed and expired are ended; the rest, failed included, are open.</summary>
    public static readonly IReadOnlyList<string> DeliverableStates = [Running, WaitingOnPerson, WaitingOnWork, Blocked, NobodyWorking, Completed, Failed, Closed, Expired];

    public static readonly TimeSpan EndedDeliverablesFor = TimeSpan.FromHours(24);
    public static readonly TimeSpan ProblemsFor = TimeSpan.FromHours(1);
    public const int MaxProblems = 20;
    public const int MaxTitles = 5;
    private const int MaxTitle = 100;
    private const int MaxMessage = 200;

    /// <summary>
    /// Only completed (declared done), closed (closed by a person) and expired (closed by the app) are ended; every
    /// other state, failed included, is open and stays in the snapshot however old its last activity (docs/cloud-link.md).
    /// </summary>
    public static bool Ended(string state) => state is Completed or Closed or Expired;

    public static JsonObject Build(OrgSummaryFacts facts, DateTimeOffset now) => new()
    {
        ["summaryVersion"] = Version,
        ["at"] = Time(now),
        ["computer"] = ComputerOf(facts.Computer, now),
        ["teams"] = TeamsOf(facts.Teams),
        ["deliverables"] = DeliverablesOf(facts.Deliverables, now),
        ["needsYou"] = NeedsYouOf(facts.Asks),
        ["problems"] = ProblemsOf(facts.Problems, now),
    };

    private static JsonObject ComputerOf(OrgComputer c, DateTimeOffset now) => new()
    {
        ["name"] = c.Name,
        ["label"] = c.Label,
        ["yawbleVersion"] = c.Version,
        ["platform"] = c.Platform,
        ["startedAt"] = Time(c.StartedAt),
        ["uptimeSeconds"] = (long)Math.Max(0, (now - c.StartedAt).TotalSeconds),
        ["runSlots"] = new JsonObject { ["used"] = c.SlotsUsed, ["total"] = c.SlotsTotal },
        ["queuedRuns"] = c.QueuedRuns,
    };

    private static JsonArray TeamsOf(IReadOnlyList<OrgTeam> teams) => new(teams.OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase).Select(t =>
    {
        var running = t.Agents.Where(a => a.State == "running").ToList();
        // An agent whose work has not started is in one of the wait states, never idle (an unknown state counts as pending).
        var waiting = t.Agents.Where(a => a.State is not ("running" or "idle")).Select(a => (Agent: a, State: WaitStateOf(a.State))).ToList();
        var idle = t.Agents.Where(a => a.State == "idle").ToList();
        int Waiting(string state) => waiting.Count(w => w.State == state);
        return (JsonNode)new JsonObject
        {
            ["name"] = t.Name,
            // The team's identity: its uid (stable) and its key (what its identifiers start with); null for a team not yet keyed.
            ["uid"] = t.Uid,
            ["key"] = t.Key,
            ["paused"] = t.Paused,
            ["archived"] = t.Archived,
            ["deliverableExpiryDays"] = t.DeliverableExpiryDays,
            // The team's scripts, counted apart: none of them is in agents, running or waiting below.
            ["scripts"] = t.Scripts,
            ["agents"] = new JsonObject
            {
                ["total"] = t.Agents.Count,
                ["running"] = running.Count,
                // Queued is only the run queue (a run slot); the other work not started is counted by why it waits.
                ["queued"] = Waiting(Bus.WaitStates.Queued),
                ["waitsForRun"] = Waiting(Bus.WaitStates.WaitsForRun),
                ["held"] = Waiting(Bus.WaitStates.Held),
                ["pending"] = Waiting(Bus.WaitStates.Pending),
                // An idle agent whose last run failed counts as errored, not idle.
                ["idle"] = idle.Count(a => !a.LastRunFailed),
                ["errored"] = idle.Count(a => a.LastRunFailed),
                // An idle agent whose last run the person stopped: counted in idle (not errored), and said here.
                ["stopped"] = idle.Count(a => a.LastRunStopped && !a.LastRunFailed),
                // An idle agent whose last run a usage or rate limit ended: counted in idle (not errored); it resumes by itself.
                ["pausedForLimit"] = idle.Count(a => a.PausedForLimit),
                // Agents with an open needs_decision (whatever their state above): the team waits on the person.
                ["waitingOnYou"] = t.WaitingOnYou,
            },
            ["running"] = new JsonArray(running.Select(a => (JsonNode)new JsonObject
            {
                ["member"] = a.Member,
                ["role"] = a.Role,
                ["doing"] = a.Doing is null ? null : Title(a.Doing),
                ["since"] = a.Since is { } s ? Time(s) : null,
            }).ToArray()),
            // Who has work not started, and why; waitsFor (the sender whose run must end first) only with waits-for-run.
            ["waiting"] = new JsonArray(waiting.Select(w => (JsonNode)new JsonObject
            {
                ["member"] = w.Agent.Member,
                ["state"] = w.State,
                ["waitsFor"] = w.State == Bus.WaitStates.WaitsForRun ? w.Agent.WaitsFor : null,
            }).ToArray()),
        };
    }).ToArray());

    private static string WaitStateOf(string state) => Bus.WaitStates.All.Contains(state) ? state : Bus.WaitStates.Pending;

    private static JsonArray DeliverablesOf(IReadOnlyList<OrgDeliverable> deliverables, DateTimeOffset now) => new(deliverables
        .Where(w => !Ended(w.State) || now - w.LastActivity <= EndedDeliverablesFor)
        .OrderByDescending(w => w.LastActivity).ThenByDescending(w => w.Id)
        .Select(w => (JsonNode)new JsonObject
        {
            // The identifier (ENG-D12); the bare number as text for a team without a key. Never a JSON integer.
            ["id"] = Teams.Ident.Show(w.TeamKey is { Length: > 0 } k ? [k] : null, Teams.IdentKind.Deliverable, w.Id),
            // The same deliverable on two computers has the same key (the id is each computer's own); null when it has none.
            ["workKey"] = w.WorkKey,
            ["team"] = w.Team,
            ["title"] = Title(w.Title),
            ["item"] = w.Item is null ? null : new JsonObject { ["id"] = w.Item, ["title"] = w.ItemTitle is null ? null : Title(w.ItemTitle) },
            ["state"] = w.State,
            // The Deliverables page's own status (DeliverableStatuses: running, needs-you, waiting, idle, stopped, completed,
            // closed, expired); null when the page has none for it.
            ["status"] = w.Status,
            ["cards"] = new JsonObject { ["done"] = w.CardsDone, ["total"] = w.CardsTotal },
            ["startedAt"] = Time(w.StartedAt),
            ["lastActivityAt"] = Time(w.LastActivity),
            ["owner"] = w.Owner,
            // When it ended (an expired one: its last real activity, not the expiry) and when the app expired it.
            ["endedAt"] = w.EndedAt is { } e ? Time(e) : null,
            ["expiredAt"] = w.ExpiredAt is { } x ? Time(x) : null,
            // When it expires if nothing happens, as on the bus.deliverables item; null while it is worked, and once ended.
            ["expiresAt"] = w.ExpiresAt is { } d ? Time(d) : null,
            // Its overall time and where it went, as on the bus.deliverables item (null without a board).
            ["time"] = w.Time?.ToJson(),
            // waitingOnWork only: slot | lease | wake | waits-for-run | held | pending, as on the Deliverables page.
            ["waitingFor"] = w.State == WaitingOnWork ? w.WaitingFor : null,
        }).ToArray());

    /// <summary>needsYou: the counts across every team, and per team the counts and the first few short titles of each kind.</summary>
    private static JsonObject NeedsYouOf(IReadOnlyList<OrgAsk> asks)
    {
        string[] kinds = ["decision", "toolCall", "network", "tool", "folder", "sync"];
        string[] keys = ["decisions", "toolCalls", "networkRequests", "toolRequests", "folderRequests", "syncNotes"];
        JsonObject Counts(IEnumerable<OrgAsk> of, bool titles)
        {
            var list = of.ToList();
            var o = new JsonObject { ["total"] = list.Count };
            for (var i = 0; i < kinds.Length; i++)
            {
                var mine = list.Where(a => a.Kind == kinds[i]).ToList();
                o[keys[i]] = titles
                    ? new JsonObject { ["count"] = mine.Count, ["titles"] = new JsonArray(mine.Take(MaxTitles).Select(a => (JsonNode)Title(a.Title)).ToArray()) }
                    : mine.Count;
            }
            return o;
        }
        var all = Counts(asks, titles: false);
        all["teams"] = new JsonArray(asks.GroupBy(a => a.Team ?? "", StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var o = Counts(g, titles: true);
                o.Insert(0, "team", g.Key.Length == 0 ? null : g.First().Team);
                return (JsonNode)o;
            }).ToArray());
        return all;
    }

    private static JsonArray ProblemsOf(IReadOnlyList<OrgProblem> problems, DateTimeOffset now) => new(problems
        .Where(p => p.Level is "warning" or "error" && p.At <= now && now - p.At <= ProblemsFor)
        .OrderByDescending(p => p.At).Take(MaxProblems)
        .Select(p => (JsonNode)new JsonObject
        {
            ["source"] = p.Source,
            ["team"] = p.Team,
            ["member"] = p.Member,
            ["at"] = Time(p.At),
            ["level"] = p.Level,
            ["message"] = Line(p.Message, MaxMessage),
        }).ToArray());

    /// <summary>
    /// The sections of <paramref name="next"/> that differ from <paramref name="last"/> (all of them when there is no
    /// last). The computer's uptime ticks every second: it alone is not a change.
    /// </summary>
    public static IReadOnlyList<string> Changed(JsonObject? last, JsonObject next) =>
        Sections.Where(s => last is null || Comparable(s, last[s]) != Comparable(s, next[s])).ToList();

    private static string Comparable(string section, JsonNode? node)
    {
        if (section == "deliverables" && node is JsonArray rows)
        {
            // An open deliverable's time grows every second, like the uptime: its ms alone are not a change (the
            // breakdown's categories still are). The section goes out in full with the next real change.
            var flows = rows.DeepClone().AsArray();
            foreach (var time in flows.Select(r => r?["time"]).OfType<JsonObject>().Where(t => t["open"]?.GetValue<bool>() == true))
            {
                time.Remove("overallMs");
                foreach (var share in (time["breakdown"] as JsonArray ?? []).OfType<JsonObject>()) share.Remove("ms");
                if (time["waitedForYou"] is JsonObject waited)
                {
                    waited.Remove("ms");
                    waited.Remove("stoodStillMs");
                }
            }
            return flows.ToJsonString();
        }
        if (section != "computer" || node is not JsonObject o) return node?.ToJsonString() ?? "null";
        var copy = o.DeepClone().AsObject();
        copy.Remove("uptimeSeconds");
        return copy.ToJsonString();
    }

    /// <summary>org.summaryChanged's data: the version, the time, which sections changed, and those sections in full.</summary>
    public static JsonObject ChangeOf(JsonObject next, IReadOnlyList<string> changed)
    {
        var sections = new JsonObject();
        foreach (var s in changed) sections[s] = next[s]?.DeepClone();
        return new JsonObject
        {
            ["summaryVersion"] = Version,
            ["at"] = next["at"]?.DeepClone(),
            ["full"] = changed.Count == Sections.Count,
            ["changed"] = new JsonArray(changed.Select(s => (JsonNode)s).ToArray()),
            ["sections"] = sections,
        };
    }

    /// <summary>A free text as the summary shows it: redacted like the Cloud Link's other reads, one line, cut short.</summary>
    public static string Line(string text, int max)
    {
        var scrubbed = Connections.SecretScrubber.Scrub(Concierge.ConciergeReadTools.Scrub(text));
        var line = scrubbed.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
        return line.Length <= max ? line : line[..(max - 1)] + "…";
    }

    private static string Title(string text) => Line(text, MaxTitle);

    private static string Time(DateTimeOffset t) => t.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
}
