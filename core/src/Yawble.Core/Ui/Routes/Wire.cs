using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Teams;

namespace Yawble.Core.Ui.Routes;

/// <summary>
/// How an answer names a team and a numbered row: a team by its uid, a row by its identifier (ENG-D12, ENG-3, ENG-M18474,
/// ENG-R482, ENG-T31, ENG-S7), never by the integer the database keeps. A team without a key shows the bare number as text.
/// </summary>
internal sealed class Wire(IReadOnlyList<TeamKeyRow> rows)
{
    private readonly Dictionary<long, TeamKeyRow> _byId = rows.ToDictionary(r => r.TeamId);
    private readonly Dictionary<string, TeamKeyRow> _byName = rows.GroupBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

    /// <summary>The keys of every team, read without the gate.</summary>
    public static async Task<Wire> ReadAsync(BusEngine bus, CancellationToken ct) => new(await bus.TeamKeysForScreenAsync(ct));

    /// <summary>The team's uid; null when it has none (or is no team).</summary>
    public string? Uid(long teamId) => _byId.GetValueOrDefault(teamId)?.Uid;

    /// <summary>The uid of the team named <paramref name="name"/> (any case); null when no team is.</summary>
    public string? UidOf(string? name) => name is null ? null : _byName.GetValueOrDefault(name)?.Uid;

    /// <summary>Row <paramref name="number"/> of <paramref name="kind"/> as the team shows it; the bare number as text for a team without a key.</summary>
    public string Shown(long teamId, IdentKind kind, long number) =>
        Ident.Show(_byId.TryGetValue(teamId, out var k) && k.Key.Length > 0 ? [k.Key] : null, kind, number);

    /// <summary>The same for the team named <paramref name="name"/>.</summary>
    public string Shown(string? name, IdentKind kind, long number) =>
        Ident.Show(name is not null && _byName.TryGetValue(name, out var k) && k.Key.Length > 0 ? [k.Key] : null, kind, number);

    /// <summary>The identifiers of <paramref name="numbers"/>, as a JSON array of text.</summary>
    public JsonArray ShownAll(long teamId, IdentKind kind, IEnumerable<long> numbers) =>
        new([.. numbers.Select(n => (JsonNode)JsonValue.Create(Shown(teamId, kind, n))!)]);

    /// <summary>The methods whose answers are named here: integrations, host tasks, triggers, scripts, the board and the backlog.</summary>
    public static bool Applies(string method) =>
        method.StartsWith("integrations.", StringComparison.Ordinal) || method.StartsWith("tasks.", StringComparison.Ordinal) || method == "hostTasks.runReport"
        || method.StartsWith("triggers.", StringComparison.Ordinal) || method.StartsWith("scripts.", StringComparison.Ordinal)
        || method.StartsWith("board.", StringComparison.Ordinal) || method.StartsWith("backlog.", StringComparison.Ordinal)
        || method.StartsWith("bus.", StringComparison.Ordinal) || method.StartsWith("deliverables.", StringComparison.Ordinal)
        || method.StartsWith("concierge.", StringComparison.Ordinal) || method.StartsWith("skills.", StringComparison.Ordinal)
        || method.StartsWith("network.", StringComparison.Ordinal) || method.StartsWith("tools.", StringComparison.Ordinal) || method.StartsWith("folder.", StringComparison.Ordinal)
        || method is "deliverableExtend" or "teams.rename" or "teams.importApply" or "teams.backgroundOps" or "teams.releaseChecklists" or "teams.releaseCheckAgain" or "teams.releaseUpdateCheckout"
            or "members.get" or "policy.teamHosts" or "runs.processes" or "git.commitsResolve";

    /// <summary>Names the answer of <paramref name="method"/> as <see cref="Rename"/> does, with the kinds of run and row that method answers.</summary>
    public static void Of(string method, Wire wire, JsonNode answer)
    {
        IdentKind? runs = method.StartsWith("tasks.", StringComparison.Ordinal) || method is "integrations.taskRuns" or "hostTasks.runReport" ? IdentKind.HostTaskRun
            : method.StartsWith("scripts.", StringComparison.Ordinal) || method.StartsWith("triggers.", StringComparison.Ordinal) ? IdentKind.ScriptRun
            : method == "runs.processes" ? IdentKind.BusRun
            : method.StartsWith("teams.release", StringComparison.Ordinal) ? IdentKind.HostTaskRun
            : null;
        IdentKind? own = method is "tasks.runs" or "tasks.testRuns" or "tasks.run" or "integrations.taskRuns" ? IdentKind.HostTaskRun
            : method is "scripts.runs" or "scripts.runGet" ? IdentKind.ScriptRun
            : method is "board.card" or "board.move" or "board.edit" or "board.comment" ? IdentKind.Card
            : method is "bus.deliverables" or "bus.closeDeliverable" or "bus.nudgeDeliverable" or "bus.deliverableExtend" or "deliverableExtend" ? IdentKind.Deliverable
            : null;
        wire.Rename(answer, runs, own);
    }

    private static readonly HashSet<string> TeamLists = new(StringComparer.Ordinal) { "teams", "offeredTeams", "teamIds" };
    private static readonly HashSet<string> DeliverableNames = new(StringComparer.Ordinal) { "deliverable", "dispatchedDeliverable", "deliverableId", "retroOf", "correlationId" };
    private static readonly HashSet<string> RunNames = new(StringComparer.Ordinal) { "runId", "waitsForRunId", "runningRunId", "queuedRunId" };
    private static readonly HashSet<string> RunLists = new(StringComparer.Ordinal) { "runningRunIds", "queuedRunIds", "runIds" };

    /// <summary>
    /// Turns the integers in an answer into names, in place: teamId (and a list named teams, offeredTeams or teamIds) into
    /// uids; deliverable, dispatchedDeliverable and deliverableId into deliverable identifiers; card and cardId into card
    /// identifiers; seq and decisionId into message identifiers; and, when <paramref name="runs"/> says what kind of run the
    /// answer's runs are, runId, waitsForRunId, runningRunId and the lists of them into run identifiers. The team an
    /// identifier starts with is the nearest teamId, or team (a name) around it. <paramref name="idOf"/> says what the id of
    /// the answer's own rows is (a card's, a run's); an id inside a list named cards is a card's.
    /// </summary>
    public void Rename(JsonNode? node, IdentKind? runs = null, IdentKind? idOf = null) => Walk(node, null, null, runs, idOf);

    private void Walk(JsonNode? node, long? teamId, string? teamName, IdentKind? runs, IdentKind? idOf)
    {
        switch (node)
        {
            case JsonArray a:
                foreach (var child in a) Walk(child, teamId, teamName, runs, idOf);
                break;
            case JsonObject o:
                if (o["teamId"] is JsonValue tv && tv.TryGetValue<long>(out var own)) { teamId = own; teamName = null; }
                else if (NameOf(o) is { } name) { teamName = name; teamId = null; }
                string Shown(IdentKind kind, long n) => teamId is { } t ? this.Shown(t, kind, n) : this.Shown(teamName, kind, n);
                foreach (var key in o.Select(kv => kv.Key).ToList())
                {
                    var value = o[key];
                    if (value is JsonValue v && v.TryGetValue<long>(out var n))
                    {
                        if (key == "teamId") o[key] = Uid(n);
                        else if (DeliverableNames.Contains(key)) o[key] = Shown(IdentKind.Deliverable, n);
                        else if (key is "card" or "cardId") o[key] = Shown(IdentKind.Card, n);
                        else if (key is "seq" or "decisionId" or "failedSeq" or "question" or "causationSeq") o[key] = Shown(IdentKind.Message, n);
                        else if (RunNames.Contains(key) && runs is { } rk) o[key] = Shown(rk, n);
                        else if (key == "id" && idOf is { } ik) o[key] = Shown(ik, n);
                        continue;
                    }
                    if (value is JsonArray list && TeamLists.Contains(key))
                    {
                        o[key] = new JsonArray([.. list.Select(item => item switch
                        {
                            JsonValue x when x.TryGetValue<long>(out var id) => (JsonNode?)Uid(id),
                            JsonObject row when row["id"] is JsonValue rid && rid.TryGetValue<long>(out var teamNumber) => Renamed(row, teamNumber),
                            _ => item?.DeepClone(),
                        })]);
                        continue;
                    }
                    if (value is JsonArray runList && RunLists.Contains(key) && runs is { } kind)
                    {
                        o[key] = new JsonArray([.. runList.Select(item => item is JsonValue x && x.TryGetValue<long>(out var id) ? (JsonNode?)Shown(kind, id) : item?.DeepClone())]);
                        continue;
                    }
                    Walk(value, teamId, teamName, runs, key == "cards" ? IdentKind.Card : key == "lastRun" ? (runs == IdentKind.ScriptRun ? IdentKind.ScriptRun : IdentKind.HostTaskRun) : null);
                }
                break;
        }

        // The team a row is about: its team (or dispatchedTeam), else the team half of a member's "Team/Name".
        static string? NameOf(JsonObject o)
        {
            if ((o["team"] ?? o["dispatchedTeam"]) is JsonValue t && t.TryGetValue<string>(out var s) && s.Length > 0) return s;
            return o["member"] is JsonValue m && m.TryGetValue<string>(out var q) && q.IndexOf('/') is > 0 and var i ? q[..i] : null;
        }

        JsonNode Renamed(JsonObject row, long teamNumber)
        {
            row["id"] = Uid(teamNumber);
            return row.DeepClone();
        }
    }
}
