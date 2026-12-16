using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using static Yawble.Core.Ui.Routes.RouteResults;

namespace Yawble.Core.Ui.Routes;

/// <summary>
/// The Monitor's reads: every team's members as its wall draws them, the feed of bus messages in plain words, the
/// members' steps, and what reached the teams' repositories.
/// </summary>
internal sealed class MonitorRoutes(BusEngine bus, Monitor.StepFeed? steps, Monitor.CodeEvents? codeEvents)
{
    /// <summary>This area's routes, each with whether it reads or changes.</summary>
    internal void Register(RouteTable routes)
    {
        routes.Read("monitor.snapshot", async (p, ct) => await MonitorSnapshotAsync(ct));
        routes.Read("monitor.messages", async (p, ct) => await MonitorMessagesAsync(p.OptLong("after") ?? 0, (int)(p.OptLong("limit") ?? 200), ct));
        // One feed row with its whole text (the feed cuts it at 240 characters): an activity line opened to read it all.
        routes.Read("monitor.message.get", async (p, ct) => await bus.FindMessageAsync(p.Long("seq"), ct) is { } m ? MonitorRow(m, whole: true, wire: await Wire.ReadAsync(bus, ct)) : null);
        routes.Read("monitor.steps", (p, ct) => MonitorSteps(p.OptLong("after") ?? 0, (int)(p.OptLong("sinceMinutes") ?? 30), (int)(p.OptLong("limit") ?? 2000)));
        routes.Read("monitor.codeEvents", (p, ct) => MonitorCodeEvents(p));
        routes.Read("monitor.readWeb", async (p, ct) => await MonitorReadWebAsync(p, ct));
    }

    /// <summary>The longest window monitor.readWeb looks back (the step feed's own, four hours).</summary>
    internal const int MaxReadWebMinutes = 240;

    /// <summary>
    /// monitor.readWeb {sinceMinutes?, limit?}: the runs' Read the web requests, ONE group per run and host, never a row
    /// per request: { groups: [{ key: "&lt;run&gt;|&lt;host&gt;", run, team, member, host, requests, refused, bytes, firstAt,
    /// lastAt }] }, oldest first. A group's counts grow while its run reads; the Monitor updates its one line.
    /// </summary>
    private async Task<JsonNode?> MonitorReadWebAsync(RpcArgs p, CancellationToken ct)
    {
        var minutes = Math.Clamp(p.OptLong("sinceMinutes") ?? 30, 1, MaxReadWebMinutes);
        var limit = (int)Math.Clamp(p.OptLong("limit") ?? 500, 1, 2000);
        var groups = await bus.ReadWebGroupsAsync(DateTimeOffset.UtcNow.AddMinutes(-minutes), limit, ct);
        var list = new JsonArray();
        foreach (var g in groups)
        {
            var slash = g.Member.IndexOf('/');
            if (slash <= 0) continue;
            list.Add(new JsonObject
            {
                ["key"] = $"{g.RunId}|{g.Host}", ["run"] = g.RunId, ["team"] = g.Member[..slash], ["member"] = g.Member[(slash + 1)..],
                ["host"] = g.Host, ["requests"] = g.Requests, ["refused"] = g.Refused, ["bytes"] = g.Bytes, ["firstAt"] = g.FirstAt, ["lastAt"] = g.LastAt,
            });
        }
        return new JsonObject { ["groups"] = list };
    }

    /// <summary>
    /// monitor.snapshot: every team as the Monitor draws it, [{ id, name, members }], in the order app.overview lists
    /// the teams. A member is its card as teams.agents sends it with its attention, without what only the team page
    /// shows (policy, model, clone): the Monitor asks once for all the teams and nothing is worked out that it does not draw.
    /// </summary>
    private async Task<JsonNode?> MonitorSnapshotAsync(CancellationToken ct)
    {
        var list = new JsonArray();
        var wire = await Wire.ReadAsync(bus, ct);
        foreach (var team in await bus.MonitorSnapshotAsync(ct))
        {
            var asking = team.Cards.Where(c => c.DecisionId is not null).Select(c => c.Member.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var members = new JsonArray();
            foreach (var card in team.Cards)
            {
                var node = S(card)!.AsObject();
                WireCard(node, team.Id, wire);
                node["attention"] =Attention(card, asking, team.Reports);
                members.Add(node);
            }
            list.Add(new JsonObject { ["id"] = wire.Uid(team.Id), ["name"] = team.Name, ["members"] = members });
        }
        return list;
    }

    /// <summary>
    /// What the member needs from a person, loudest first: "decision" (a question of its is open), "blocked" (its last
    /// report said it is blocked), "failed" (its last run failed), "stopped" (the person stopped its last run: shown
    /// quietly, not as a failure), "paused" (its last run ended on a usage or rate limit; it resumes by itself); null when nothing. The faces' rings show it.
    /// </summary>
    internal static string? Attention(AgentCard card, IReadOnlySet<string> asking, IReadOnlyDictionary<string, Message> reports)
    {
        if (asking.Contains(card.Member.Name)) return "decision";
        if (card.State == "running") return null;
        if (reports.TryGetValue(card.Member.Name, out var last) && last.Type == MessageTypes.Blocked) return "blocked";
        if (card.LastRunStopped) return "stopped";
        if (card.PausedForLimit) return "paused";
        return card.LastRunFailed ? "failed" : null;
    }

    /// <summary>
    /// The Monitor's feed: bus messages in plain words. Each says its kind (instruction, completed, failed, handback,
    /// progress, blocked, decision, done), the team and member it is about (an instruction's addressee, a report's
    /// sender), who sent it (person, host or a member), a short text, and its deliverable.
    /// </summary>
    private async Task<JsonNode?> MonitorMessagesAsync(long after, int limit, CancellationToken ct)
    {
        var (end, messages) = await bus.MessagesPageAsync(after, limit, ct);
        var list = new JsonArray();
        var wire = await Wire.ReadAsync(bus, ct);
        foreach (var m in messages)
            if (MonitorRow(m, wire: wire) is { } row) list.Add(row);
        return new JsonObject { ["end"] = end, ["messages"] = list };
    }

    /// <summary>
    /// monitor.steps {after?, sinceMinutes?, limit?}: the members' steps read from their runs' transcripts
    /// (Monitor/StepFeed), {end, pending, steps: [{id, at, team, member, run, kind, tool, target}]}. Without a feed
    /// (no data folder) there are none.
    /// </summary>
    private JsonObject MonitorSteps(long after, int sinceMinutes, int limit)
    {
        if (steps is null) return new JsonObject { ["end"] = after, ["pending"] = false, ["steps"] = new JsonArray() };
        var (end, list, pending) = steps.Read(after, sinceMinutes, limit);
        var array = new JsonArray();
        foreach (var s in list) array.Add(s.ToJson());
        return new JsonObject { ["end"] = end, ["pending"] = pending, ["steps"] = array };
    }

    /// <summary>
    /// monitor.codeEvents {team?, since?, until?, after?, limit?}: what really reached the team repository (see
    /// Monitor/CodeEvents), oldest first: [{id, kind: commit|merge-team|landed|push, team, member?, branch, sha, message,
    /// files: [{path, status, oldPath?}], at, recordedAt, deliverableId?, into?, branches?}]. since/until are ISO times
    /// filtering <c>at</c>; after is an id cursor. Without a store there are none.
    /// </summary>
    private JsonArray MonitorCodeEvents(RpcArgs p)
    {
        var array = new JsonArray();
        if (codeEvents is null) return array;
        static DateTimeOffset? Time(RpcArgs p, string key)
        {
            if (p.OptStr(key) is not { } text) return null;
            return DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var t)
                ? t : throw new RpcException("bad_params", $"{key} must be an ISO time");
        }
        foreach (var e in codeEvents.Read(p.OptStr("team"), Time(p, "since"), Time(p, "until"), p.OptLong("after") ?? 0, (int)(p.OptLong("limit") ?? 2000)))
            array.Add(e.ToJson());
        return array;
    }

    /// <summary>
    /// A member card on the wire: the team its uid (a member keeps its number, which has no identifier kind), and the
    /// run, host run, open question and deliverables as identifiers.
    /// </summary>
    internal static void WireCard(JsonObject card, long teamId, Wire wire)
    {
        if (card["member"] is JsonObject m)
        {
            if (m.ContainsKey("teamId")) m["teamId"] = wire.Uid(teamId);
        }
        if (card["runId"] is JsonValue run && run.TryGetValue<long>(out var runId)) card["runId"] = wire.Shown(teamId, Teams.IdentKind.BusRun, runId);
        if (card["decisionId"] is JsonValue d && d.TryGetValue<long>(out var seq)) card["decisionId"] = wire.Shown(teamId, Teams.IdentKind.Message, seq);
        if (card["runDeliverables"] is JsonArray ds) card["runDeliverables"] = wire.ShownAll(teamId, Teams.IdentKind.Deliverable, ds.Select(n => n!.GetValue<long>()));
        if (card["waitingOnHostRun"] is JsonObject w && w["runId"] is JsonValue hr && hr.TryGetValue<long>(out var hostRun)) w["runId"] = wire.Shown(teamId, Teams.IdentKind.HostTaskRun, hostRun);
    }

    /// <summary>A bus message as a feed row, or null when the feed leaves it out; its text cut at 240 characters unless whole.</summary>
    internal static JsonObject? MonitorRow(Message m, bool whole = false, Wire? wire = null)
    {
        static (string? Team, string? Member) Split(string qualified) =>
            qualified.IndexOf('/') is > 0 and var i ? (qualified[..i], qualified[(i + 1)..]) : (null, null);
        JsonObject? payload = null;
        try { payload = JsonNode.Parse(m.Payload) as JsonObject; } catch (JsonException) { }
        string? Field(string name) => payload?[name] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;

        string kind;
        string? text;
        (string? team, string? member) about;
        if (m.Type.StartsWith(MessageTypes.InstructionPrefix, StringComparison.Ordinal))
        {
            kind = "instruction";
            about = Split(m.Type[MessageTypes.InstructionPrefix.Length..]);
            text = Field("text");
        }
        else
        {
            (kind, text) = m.Type switch
            {
                MessageTypes.Completed => ("completed", Field("reason")),
                // A run the person stopped is recorded failed with class "stopped": the feed says "stopped".
                MessageTypes.Failed => (Field("failureClass") == FailureClasses.Stopped ? "stopped" : "failed", Field("reason")),
                MessageTypes.Handback => ("handback", Field("delivered")),
                MessageTypes.Progress => ("progress", Field("status")),
                MessageTypes.Blocked => ("blocked", Field("reason")),
                MessageTypes.NeedsDecision => ("decision", Field("question")),
                MessageTypes.DeliverableCompleted => ("done", Field("delivered")),
                _ => ("other", null),
            };
            if (kind == "other") return null;
            about = Split(m.Source);
        }
        if (about.team is null) return null;
        var from = m.Source is MessageTypes.PersonSource or MessageTypes.HostSource ? m.Source : Split(m.Source).Member ?? m.Source;
        if (!whole && text is { Length: > 240 }) text = text[..240] + "…";
        var row = new JsonObject
        {
            ["seq"] = wire is null ? m.Seq : wire.Shown(about.team, Teams.IdentKind.Message, m.Seq), ["kind"] = kind, ["team"] = about.team, ["member"] = about.member, ["from"] = from,
            ["text"] = text, ["deliverable"] = wire is null ? m.CorrelationId : wire.Shown(about.team, Teams.IdentKind.Deliverable, m.CorrelationId), ["at"] = m.OccurredAt.ToString("O"),
        };
        // A run's end row says how it ended: failureClass is null for a completed run.
        if (m.Type is MessageTypes.Failed or MessageTypes.Completed)
            row["failureClass"] = m.Type == MessageTypes.Failed ? Field("failureClass") ?? FailureClasses.Failed : null;
        return row;
    }
}
