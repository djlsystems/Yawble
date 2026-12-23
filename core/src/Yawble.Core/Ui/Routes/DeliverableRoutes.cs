using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using static Yawble.Core.Ui.Routes.RouteResults;
using static Yawble.Core.Ui.Routes.MonitorRoutes;

namespace Yawble.Core.Ui.Routes;

/// <summary>
/// Deliverables: a team's list with Close, Stop, Nudge and Extend, and the Deliverables page's list of every team's
/// deliverables and one deliverable in full.
/// </summary>
internal sealed class DeliverableRoutes(BusEngine engine) : BusRoutes(engine)
{
    /// <summary>This area's routes, each with whether it reads or changes.</summary>
    internal void Register(RouteTable routes)
    {
        // retros: true includes the Managers' retrospectives (the person's lists leave them out by default).
        routes.Read("bus.deliverables", async (p, ct) => await TeamDeliverablesAsync(p, ct));
        routes.Change("bus.closeDeliverable", async (p, ct) => OfTeam(S(await bus.CloseDeliverableAsync(await TeamNameOf(p.Long("teamId"), ct), p.Long("deliverable"), p.OptStr("reason"), ct)), p.Long("teamId")));
        routes.Change("bus.stopDeliverable", async (p, ct) => new JsonObject { ["stopped"] = await bus.StopDeliverableAsync(await TeamNameOf(p.Long("teamId"), ct), p.Long("deliverable"), ct) });
        routes.Change("bus.nudgeDeliverable", async (p, ct) => OfTeam(S(await bus.NudgeDeliverableAsync(await TeamNameOf(p.Long("teamId"), ct), p.Long("deliverable"), p.OptStr("note"), ct)), p.Long("teamId")));
        // Extend: resets an open deliverable's idle clock. teamId is optional (the deliverable names its team).
        routes.Change("deliverableExtend", async (p, ct) => await ExtendAsync(p, ct));
        routes.Change("bus.deliverableExtend", async (p, ct) => await ExtendAsync(p, ct));
        // The Deliverables page: every team's deliverables, and one in full (reads only).
        routes.Read("deliverables.list", async (p, ct) => await DeliverablesListAsync(p, ct));
        routes.Read("deliverables.get", async (p, ct) => await DeliverableGetAsync(p.Long("deliverable"), ct));
        // Rate and usage holds: who waits for which limit and until when (all: true includes the recently ended ones),
        // and the person's Resume of one hold (key) or of every hold on an agent CLI (agent).
        routes.Read("bus.usageHolds", async (p, ct) => await UsageHoldsAsync(p, ct));
        routes.Change("bus.usageHoldResume", async (p, ct) => await UsageHoldResumeAsync(p, ct));
    }

    /// <summary>
    /// bus.usageHolds {teamId?, all?}: {holds: [{failedSeq, deliverable, member, key, scope, agent, credential, kind, until,
    /// resetKnown, actionRequired, step, reason, evidence, since, active, endedBy}], maxAutomaticResumes, now}. With teamId,
    /// the holds of that team's members and the agent holds on any of its members' accounts.
    /// </summary>
    private async Task<JsonNode> UsageHoldsAsync(RpcArgs p, CancellationToken ct)
    {
        var all = p.OptBool("all") ?? false;
        var holds = await bus.UsageHoldsAsync(all, ct);
        if (p.OptLong("teamId") is { } teamId)
        {
            var team = await TeamNameOf(teamId, ct);
            var accounts = await bus.AgentAccountsOfTeamAsync(team, ct);
            holds = [.. holds.Where(h => h.Member.StartsWith(team + "/", StringComparison.OrdinalIgnoreCase)
                || (h.Scope == UsageLimitPolicy.AgentScope && accounts.Select(UsageLimitPolicy.ReadKey).Contains(h.Key, StringComparer.OrdinalIgnoreCase)))];
        }
        return new JsonObject
        {
            ["holds"] = new JsonArray([.. holds.Select(h => (JsonNode)h.ToJson())]),
            ["maxAutomaticResumes"] = BusEngine.MaxAutomaticResumes,
            ["now"] = bus.UtcNow.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        };
    }

    /// <summary>bus.usageHoldResume {key} or {agent}: ends those active holds; {resumed: [hold...]}. Neither, or both: bad_params.</summary>
    private async Task<JsonNode> UsageHoldResumeAsync(RpcArgs p, CancellationToken ct)
    {
        var key = p.OptStr("key");
        var agent = p.OptStr("agent");
        if (string.IsNullOrWhiteSpace(key) == string.IsNullOrWhiteSpace(agent))
            throw new RpcException("bad_params", "give key (one hold) or agent (every hold on that agent CLI), not both");
        var ended = await bus.ResumeUsageHoldsAsync(key, agent, "person", ct);
        return new JsonObject { ["resumed"] = new JsonArray([.. ended.Select(h => (JsonNode)h.ToJson())]) };
    }

    /// <summary>
    /// bus.deliverables {teamId, limit?, retros?}: the team's deliverables, each with the Deliverables page's status and
    /// waitingFor, so the Teams list and the Monitor say "Being worked" only while a run is on it, as the page does. An
    /// ended one's status is its state; an open one the page does not list for this team (another team's): null.
    /// </summary>
    private async Task<JsonNode> TeamDeliverablesAsync(RpcArgs p, CancellationToken ct)
    {
        var teamId = p.Long("teamId");
        var list = await bus.DeliverablesForScreenAsync(await ScreenTeamNameOf(teamId, ct), (int)(p.OptLong("limit") ?? 30), ct, retros: p.OptBool("retros") ?? false);
        var page = (await bus.DeliverablesPageAsync(teamId, null, "open", 1, include: null, retros: true, ct)).Rows.ToDictionary(r => r.Summary.Id);
        var items = S(list)!.AsArray();
        foreach (var (w, node) in list.Zip(items))
        {
            var o = node!.AsObject();
            o["teamId"] = teamId;
            var row = page.GetValueOrDefault(w.Id);
            o["status"] = w.State != "open" ? w.State : row?.Status;
            o["waitingFor"] = row?.WaitingFor;
            o["memoryWait"] = S(row?.MemoryWait);
            o["kernelMemoryHold"] = S(row?.KernelMemoryHold);
        }
        return items;
    }

    /// <summary>How many of a deliverable's messages deliverables.get gives (newest first).</summary>
    public const int DeliverableMessages = 30;

    /// <summary>
    /// deliverables.list {teamId?, q?, state?, goal? (a goal's id, or "none"), limit?, retros?, tz?}: {deliverables, counts, truncated, backlog, now}.
    /// Without retros: true the Managers' retrospectives are left out of the rows and the counts; counts.retros says how many there are.
    /// tz: an IANA zone (missing, this computer's), read as stats.workSeries reads it (<see cref="StatsRoutes.ZoneOf"/>; a bad one
    /// is a bad_params error): counts.completedToday is the completed deliverables whose end (its span's end, else its end
    /// message) falls in today's local day there, the same number stats.workSeries' Day bucket for today counts as completed.
    /// </summary>
    private async Task<JsonNode> DeliverablesListAsync(RpcArgs p, CancellationToken ct)
    {
        var (zone, _) = StatsRoutes.ZoneOf(p);
        var f = await FilterAsync(bus, p, ct);
        var page = await bus.DeliverablesPageAsync(f.TeamId, f.Q, f.State, f.Limit, f.Include, f.Retros, ct, zone);
        var (assigned, goals) = (f.Assigned, f.Goals);
        var stalls = bus.StallsNow();
        var keys = await TeamKeysByIdAsync(ct);
        return new JsonObject
        {
            ["deliverables"] = new JsonArray([.. page.Rows.Select(r => (JsonNode)WithGoal(DeliverableRowJson(r, stalls, keys), r.Summary.Id, assigned, goals))]),
            ["counts"] = new JsonObject([.. page.Counts.Select(kv => new KeyValuePair<string, JsonNode?>(kv.Key, kv.Value))]),
            ["truncated"] = page.Truncated,
            // The window may always read the backlog; the Cloud Link sets this per viewer (RemoteAccess.ShapeResult).
            ["backlog"] = true,
            ["now"] = page.Now.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        };
    }

    /// <summary>deliverables.list's filter as read from a call: the team, text, state and goal filters, retros, and the row cap.</summary>
    internal sealed record ListFilter(long? TeamId, string? Q, string? State, Func<long, bool>? Include, bool Retros, int Limit,
        IReadOnlyDictionary<long, long> Assigned, IReadOnlyDictionary<long, Goals.Goal> Goals);

    /// <summary>
    /// Reads deliverables.list's filter {teamId?, q?, state?, goal?, limit?, retros?} from <paramref name="p"/>: the one reader
    /// of it, for deliverables.list and stats.workSeries' filter alike, so both keep exactly the same deliverables.
    /// </summary>
    internal static async Task<ListFilter> FilterAsync(BusEngine bus, RpcArgs p, CancellationToken ct)
    {
        if (p["limit"] is JsonValue lv && !RpcArgs.WholeNumber(lv, out _)) throw new RpcException("bad_params", "limit must be a number");
        long? teamId = p["teamId"] is null ? null : p.Long("teamId");
        if (bus.Board is { } board) await board.ProjectAsync(ct); // the cards and times include everything said so far
        var (assigned, goals) = await bus.DeliverableGoalsAsync(ct);
        var include = GoalFilter(p, assigned, goals);
        return new ListFilter(teamId, p.OptStr("q"), p.OptStr("state"), include, p.OptBool("retros") ?? false,
            (int)(p.OptLong("limit") ?? BusScreens.DefaultPageLimit), assigned, goals);
    }

    /// <summary>The team keys by the team's integer id (read without the gate), for the identifiers a row's answer shows.</summary>
    private async Task<IReadOnlyDictionary<long, TeamKeyRow>> TeamKeysByIdAsync(CancellationToken ct) =>
        (await bus.TeamKeysForScreenAsync(ct)).ToDictionary(k => k.TeamId);

    /// <summary>Row <paramref name="number"/> of <paramref name="kind"/> as its team shows it (ENG-D12); the bare number for a team without a key.</summary>
    private static string Shown(IReadOnlyDictionary<long, TeamKeyRow> keys, long teamId, Teams.IdentKind kind, long number) =>
        Teams.Ident.Show(keys.TryGetValue(teamId, out var k) && k.Key.Length > 0 ? [k.Key] : null, kind, number);

    /// <summary>
    /// deliverables.get {deliverable (ENG-D12, 12 or "12")}: {deliverable, cards, messages, spec, backlog}. The deliverable, its
    /// cards and its messages are named by their identifiers (ENG-D12, ENG-3, ENG-M18474), never by an integer.
    /// </summary>
    private async Task<JsonNode> DeliverableGetAsync(long deliverable, CancellationToken ct)
    {
        var board = bus.Board;
        if (board is not null) await board.ProjectAsync(ct);
        var row = await bus.DeliverableRowAsync(deliverable, ct) ?? throw new RpcException("no_such_deliverable", $"there is no deliverable {deliverable}");
        var keys = await TeamKeysByIdAsync(ct);
        var cards = new JsonArray();
        if (board is not null)
        {
            var live = await bus.LiveActivityAsync(ct);
            var now = board.Store.UtcNow();
            var lanes = Board.Lanes.All.Select(l => l.Id).ToList();
            // Read without the gate: the window polls this call and must not stall while the gate is held.
            var teams = await bus.TeamsForScreenAsync(ct);
            foreach (var c in board.Store.CardsOfDeliverable(deliverable).OrderBy(c => lanes.IndexOf(c.Lane) is var i && i < 0 ? lanes.Count : i).ThenBy(c => c.Id))
                cards.Add(new JsonObject
                {
                    ["id"] = Shown(keys, row.TeamId, Teams.IdentKind.Card, c.Id), ["title"] = c.Title, ["lane"] = c.Lane, ["member"] = c.Member, ["status"] = c.Status,
                    ["time"] = board.Timeline.OfCard(c, live, now).Time.ToJson(),
                    // What a finished card not yet in Done waits on, as the board's cards carry it; null otherwise.
                    ["waiting"] = Board.BoardService.Waiting(c, teams),
                });
        }
        var thread = await bus.DeliverableThreadAsync(deliverable, ct);
        var messages = new JsonArray();
        foreach (var m in thread.Reverse())
        {
            if (messages.Count >= DeliverableMessages) break;
            if (DeliverableMessageRow(m, n => Shown(keys, row.TeamId, Teams.IdentKind.Message, n)) is { } node) messages.Add(node);
        }
        var (assigned, goals) = await bus.DeliverableGoalsAsync(ct);
        return new JsonObject
        {
            ["deliverable"] = WithGoal(DeliverableRowJson(row, bus.StallsNow(), keys), deliverable, assigned, goals),
            ["cards"] = cards,
            ["messages"] = messages,
            ["spec"] = row.Item?.Spec,
            ["backlog"] = true,
        };
    }

    /// <summary>A deliverable row with its goal: {id, name}, or null when it is Unassigned.</summary>
    private static JsonObject WithGoal(JsonObject row, long deliverable, IReadOnlyDictionary<long, long> assigned, IReadOnlyDictionary<long, Goals.Goal> goals)
    {
        row["goal"] = assigned.TryGetValue(deliverable, out var g) && goals.TryGetValue(g, out var goal) ? new JsonObject { ["id"] = goal.Id, ["name"] = goal.Name } : null;
        return row;
    }

    /// <summary>deliverables.list's goal filter: a goal's id (its deliverables), "none" (the Unassigned ones), or absent (all).</summary>
    private static Func<long, bool>? GoalFilter(RpcArgs p, IReadOnlyDictionary<long, long> assigned, IReadOnlyDictionary<long, Goals.Goal> goals)
    {
        if (p["goal"] is not JsonValue v) return null;
        if (v.TryGetValue<string>(out var s))
        {
            if (string.Equals(s.Trim(), "none", StringComparison.OrdinalIgnoreCase)) return d => !assigned.ContainsKey(d);
            if (!long.TryParse(s.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
                throw new RpcException("bad_params", "goal must be a goal's id or \"none\"");
            return ById(parsed);
        }
        return RpcArgs.WholeNumber(v, out var id) ? ById(id) : throw new RpcException("bad_params", "goal must be a goal's id or \"none\"");

        // A goal deleted since the page asked (another window, the Concierge): its deliverables are none, not an error.
        Func<long, bool> ById(long id) => d => goals.ContainsKey(id) && assigned.TryGetValue(d, out var g) && g == id;
    }

    /// <summary>
    /// A DeliverableRow on the wire: bus.deliverables' summary fields, then the Deliverables page's own. The deliverable is
    /// its identifier (ENG-D12), the team its uid and key, the owner and each working member their name: no integer id.
    /// </summary>
    internal static JsonObject DeliverableRowJson(DeliverableRow r, IReadOnlyDictionary<long, StallShown> stalls, IReadOnlyDictionary<long, TeamKeyRow> keys)
    {
        var node = S(r.Summary)!.AsObject();
        node["id"] = Shown(keys, r.TeamId, Teams.IdentKind.Deliverable, r.Summary.Id);
        node["team"] = r.Team;
        node["teamId"] = keys.GetValueOrDefault(r.TeamId)?.Uid;
        node["teamKey"] = keys.GetValueOrDefault(r.TeamId)?.Key;
        node["status"] = r.Status;
        node["waitingFor"] = r.WaitingFor;
        // With waitingFor slot: {inUseMb, budgetMb, text} when the queue waits for memory rather than a run slot.
        node["memoryWait"] = S(r.MemoryWait);
        // With waitingFor slot: {pagedPoolMb, percentOfRam, holdPercent, text} while the kernel memory watchdog holds every start.
        node["kernelMemoryHold"] = S(r.KernelMemoryHold);
        node["working"] = r.Working;
        node["item"] = r.Item is { } i ? new JsonObject { ["label"] = i.Label, ["title"] = i.Title, ["archived"] = i.Archived } : null;
        // State is running | lease | queued | waits-for-run | held | pending; waitsFor names the sender with waits-for-run;
        // memoryWait (queued only) says the queue waits for memory; kernelMemoryHold (queued only) that the watchdog holds it.
        node["members"] = new JsonArray([.. r.Members.Select(m => (JsonNode)new JsonObject
        {
            ["name"] = m.Name, ["state"] = m.State, ["waitsFor"] = m.WaitsFor, ["memoryWait"] = S(m.MemoryWait),
            ["kernelMemoryHold"] = S(m.KernelMemoryHold),
        })]);
        // The stall watcher nudged its Manager or raised it, and nothing is in motion: { stalledSince, nudges, raised }; null otherwise.
        node["stall"] = StallJson.Of(stalls, r.Summary.Id);
        return node;
    }

    /// <summary>One message of deliverables.get in plain words (the Monitor's wording, plus a deliverable's close and expiry); null for the rest.</summary>
    internal static JsonObject? DeliverableMessageRow(Message m, Func<long, string> shownSeq)
    {
        if (MonitorRow(m) is { } row)
        {
            row.Remove("team");
            row.Remove("deliverable");
            row.Remove("failureClass");
            return Ordered(shownSeq(row["seq"]!.GetValue<long>()),row["at"]!.GetValue<string>(), row["kind"]!.GetValue<string>(),
                row["from"]?.GetValue<string>(), row["member"]?.GetValue<string>(), row["text"]?.GetValue<string>());
        }
        if (m.Type is not (MessageTypes.DeliverableClosed or MessageTypes.DeliverableExpired)) return null;
        string? text = null;
        try
        {
            if (JsonNode.Parse(m.Payload) is JsonObject p)
                text = (m.Type == MessageTypes.DeliverableClosed ? p["reason"] : p["detail"] ?? p["reason"]) is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;
        }
        catch (JsonException) { }
        if (text is { Length: > 240 }) text = text[..240] + "…";
        return Ordered(shownSeq(m.Seq), m.OccurredAt.ToString("O"), m.Type == MessageTypes.DeliverableClosed ? "closed" : "expired", m.Source, null, text);

        static JsonObject Ordered(string seq, string at, string kind, string? from, string? member, string? text) => new()
        {
            ["seq"] = seq, ["at"] = at, ["kind"] = kind, ["from"] = from, ["member"] = member, ["text"] = text,
        };
    }

    /// <summary>deliverableExtend({ deliverable, teamId? }): the deliverable as the list shows it after the Extend.</summary>
    private async Task<JsonNode?> ExtendAsync(RpcArgs p, CancellationToken ct)
    {
        var deliverable = p.Long("deliverable");
        var team = p.OptLong("teamId") is { } teamId ? await TeamNameOf(teamId, ct)
            : await bus.DeliverableTeamAsync(deliverable, ct) ?? throw new RpcException("no_such_deliverable", $"there is no deliverable {deliverable}");
        var summary = await bus.ExtendDeliverableAsync(team, deliverable, ct);
        return OfTeam(S(summary), await TeamIdOfAsync(team, ct));
    }

    /// <summary>The answer's row with its team's number added, which the wire turns into the team's uid and the row's id into its identifier.</summary>
    private static JsonNode? OfTeam(JsonNode? row, long teamId)
    {
        if (row is JsonObject o) o["teamId"] = teamId;
        return row;
    }

    private async Task<long> TeamIdOfAsync(string team, CancellationToken ct) =>
        (await bus.TeamsForScreenAsync(ct)).First(t => string.Equals(t.Name, team, StringComparison.OrdinalIgnoreCase)).Id;
}
