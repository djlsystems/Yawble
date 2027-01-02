using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Teams;

namespace Yawble.Core.Bus;

/// <summary>A deliverable with what it needs from the person (needs.outlook). <paramref name="Listed"/> false: the Manager gave no list.</summary>
public sealed record DeliverableNeeds(long TeamId, long Deliverable, string Title, bool Listed, string? UpdatedAt, IReadOnlyList<PersonNeedShown> Lines);

/// <summary>A team's open deliverables, and its waiting asks that belong to none of them.</summary>
public sealed record TeamOutlook(long TeamId, string Team, IReadOnlyList<DeliverableNeeds> Deliverables, IReadOnlyList<PersonNeedShown> Other);

public sealed partial class BusScreens
{
    internal Task<bool> HasPersonNeedsAsync(long teamId, long deliverable, CancellationToken ct) =>
        ReadRowsAsync(store => store.PersonNeeds(teamId, deliverable) is not null, ct);

    /// <summary>
    /// What the teams' open deliverables need from the person (needs.outlook), of one team or of every team that is not
    /// archived: a read that changes nothing, without the gate.
    /// </summary>
    internal Task<IReadOnlyList<TeamOutlook>> PersonNeedsAsync(long? teamId, Func<BusStore, long, string, IReadOnlyList<PersonAsk>> waiting, CancellationToken ct,
        bool listedOnly = false) =>
        ReadRowsAsync<IReadOnlyList<TeamOutlook>>(store =>
        {
            var teams = new List<TeamOutlook>();
            // The bell asks for the lists alone: a team that gave none costs it nothing more.
            var listing = listedOnly ? store.TeamsWithPersonNeeds() : null;
            foreach (var team in store.Teams().Where(t => (teamId is null ? !t.Archived : t.Id == teamId) && (listing?.Contains(t.Id) ?? true)))
            {
                var asks = waiting(store, team.Id, team.Name);
                var named = new HashSet<string>(StringComparer.Ordinal);
                var open = store.OpenDeliverablesOf(team.Name);
                var deliverables = new List<DeliverableNeeds>();
                foreach (var id in open)
                {
                    var stored = store.PersonNeeds(team.Id, id);
                    var lines = stored is { } s ? PersonNeedRules.Stored(s.Lines) : [];
                    named.UnionWith(lines.Where(l => l.Request is not null).Select(l => l.Request!));
                    deliverables.Add(new(team.Id, id, MessageFields.TitleOf(store.Find(id)), stored is not null, stored?.UpdatedAt,
                        PersonNeedRules.Merge(lines, [.. asks.Where(a => a.Deliverable == id)], r => BusEngine.RequestOf(store, team.Id, r))));
                }
                var other = PersonNeedRules.Merge([], [.. asks.Where(a => !open.Contains(a.Deliverable) && (a.Request is not { } r || !named.Contains(r)))], _ => null);
                // A line of one deliverable may name a request of none: it is that line, not also a line of its own.
                deliverables = [.. deliverables.Select(d => d with { Lines = [.. d.Lines.Where(l => l.Listed || l.Request is not { } r || !named.Contains(r))] })];
                if (listedOnly) deliverables = [.. deliverables.Where(d => d.Listed)];
                if (deliverables.Count > 0 || other.Count > 0) teams.Add(new(team.Id, team.Name, deliverables, other));
            }
            return teams;
        }, ct);
}

public sealed partial class BusEngine
{
    internal static PersonAsk? RequestOf(BusStore store, long teamId, string request) =>
        PersonNeedRules.ReadRequest(request) is var (kind, id) ? store.PersonRequest(teamId, kind, id) : null;

    /// <summary>Every open deliverable's needs, as needs.outlook reads them: of one team, or of all.</summary>
    public Task<IReadOnlyList<TeamOutlook>> PersonNeedsForScreenAsync(long? teamId, CancellationToken ct = default) =>
        Screens.PersonNeedsAsync(teamId, WaitingForPerson, ct);

    /// <summary>Whether the Manager gave this deliverable a list (an empty one counts).</summary>
    internal Task<bool> HasPersonNeedsAsync(long teamId, long deliverable, CancellationToken ct) =>
        Screens.HasPersonNeedsAsync(teamId, deliverable, ct);

    /// <summary>The open deliverables that have a list, for the bell.</summary>
    internal Task<IReadOnlyList<TeamOutlook>> ListedPersonNeedsAsync(CancellationToken ct) =>
        Screens.PersonNeedsAsync(null, WaitingForPerson, ct, listedOnly: true);

    /// <summary>
    /// What of a team waits for the person now: its pending requests, its open questions and the deliverables blocked on
    /// the person. Reads only.
    /// </summary>
    private IReadOnlyList<PersonAsk> WaitingForPerson(BusStore store, long teamId, string team)
    {
        static DateTimeOffset? When(string at) =>
            DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var when) ? when : null;
        var list = new List<PersonAsk>();
        void Add(string kind, long id, long? deliverable, string at, string lineKind, string what) =>
            list.Add(new(kind, id, deliverable ?? 0, PersonNeedRules.Waiting, When(at), lineKind, PersonNeedRules.Short(what)));

        var programs = Integrations?.HostTasks?.Service.Store.PendingAsks(teamId) ?? [];
        foreach (var a in programs) Add("approval", a.Id, a.Deliverable, a.At, "program", Tasks.HostTaskRpc.AskTitle(a));
        foreach (var a in (Integrations?.Asks(teamId, pendingOnly: true) ?? []).Where(a => !a.Integration.StartsWith("task:", StringComparison.Ordinal)))
            Add("approval", a.Id, a.Deliverable, a.At, "cloud", $"{a.Integration} {a.Action ?? (a.Args.Count > 0 ? a.Args[0] : "")}");
        foreach (var a in NetworkAsks?.Asks(pendingOnly: true, teamId) ?? []) Add("network", a.Id, a.Deliverable, a.At, "host", $"Reach {a.Host}");
        foreach (var a in ToolAsks?.Asks(openOnly: true, teamId) ?? []) Add("tool", a.Id, a.Deliverable, a.At, "tool", $"Install {a.Tool}");
        foreach (var a in FolderAsks?.Asks(openOnly: true, teamId) ?? []) Add("folder", a.Id, a.Deliverable, a.At, "folder", $"{a.Access} {a.Path}");
        foreach (var q in store.OpenDecisions(team))
            list.Add(new("question", q.Seq, q.CorrelationId, PersonNeedRules.Waiting, q.OccurredAt, "decision", PersonNeedRules.Short(DecisionAsk.Read(q.Payload).Headline)));
        // A blocked report that names requests is those requests, each a line of its own already.
        foreach (var b in BlockedOnPersonNow().Where(b => b.TeamId == teamId && (b.RequestIds?.Count ?? 0) == 0))
            list.Add(new("blocked", b.Deliverable, b.Deliverable, PersonNeedRules.Waiting, b.At, "other",
                PersonNeedRules.Short(b.Sentence is { Length: > 0 } sentence ? sentence : b.Ask)));
        return list;
    }

    /// <summary>
    /// person_needs: the Manager writes (set: the whole list) or reads (show) what its run's deliverable will need from
    /// the person. It only records: a line allows nothing, and nothing runs because of one.
    /// </summary>
    internal async Task<string> PersonNeedsAsync(RunContext run, JsonObject args, CancellationToken ct)
    {
        if (run.Member.Role != MemberRole.Manager) throw new BusRefusal("not_allowed", "only the Manager says what the team will need from the person");
        var action = args["action"] switch
        {
            null => "set",
            JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>(),
            _ => "",
        };
        if (action is not ("set" or "show")) throw new BusRefusal("bad_params", "action is set or show");
        var deliverable = run.Deliverable;
        if (deliverable == 0) throw new BusRefusal("no_deliverable", "this run has no deliverable to list needs for");
        var teamId = run.Member.TeamId;
        var keys = KeysOfTeam(teamId);
        return await WithGate(() =>
        {
            if (action == "set")
            {
                var lines = PersonNeedRules.Read(args["lines"], (n, at) => CardOfDeliverable(n, at, run.Member.Team, deliverable, keys));
                var former = _store.PersonNeeds(teamId, deliverable) is { } had ? PersonNeedRules.Stored(had.Lines) : [];
                foreach (var line in lines)
                {
                    // A line that named it before may go on naming it, though the request's row is gone since.
                    if (line.Request is not { } request || former.Any(f => f.Key == line.Key && f.Request == request)) continue;
                    // A gateway's refusal can be of no deliverable; it is still the team's.
                    if (RequestOf(_store, teamId, request) is not { } asked || (asked.Deliverable != 0 && asked.Deliverable != deliverable))
                        throw new BusRefusal("bad_params", $"line '{line.Key}': {request} is no request of this team in this deliverable. Nothing was stored.");
                }
                _store.SavePersonNeeds(teamId, deliverable, PersonNeedRules.Write(lines), _store.Clock.GetUtcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
            }
            return PersonNeedsText(teamId, run.Member.Team, deliverable, keys);
        }, ct);
    }

    private long CardOfDeliverable(JsonNode? node, string at, string team, long deliverable, IReadOnlyCollection<string>? keys)
    {
        long? id = node is JsonValue v
            ? v.GetValueKind() == JsonValueKind.Number ? (v.TryGetValue<long>(out var n) ? n : null)
                : v.GetValueKind() == JsonValueKind.String ? Ident.NumberOf(v.GetValue<string>(), IdentKind.Card, keys) : null
            : null;
        if (id is not { } card) throw new BusRefusal("bad_params", $"{at}: cards holds card ids ({Ident.Expected(IdentKind.Card)}). Nothing was stored.");
        if (Board?.Card(card) is not { } row || !string.Equals(row.Team, team, StringComparison.OrdinalIgnoreCase) || row.Deliverable != deliverable)
            throw new BusRefusal("bad_params", $"{at}: card {Ident.Show(keys, IdentKind.Card, card)} is no card of this deliverable. Nothing was stored.");
        return card;
    }

    private string PersonNeedsText(long teamId, string team, long deliverable, IReadOnlyCollection<string>? keys)
    {
        var stored = _store.PersonNeeds(teamId, deliverable);
        var lines = PersonNeedRules.Merge(stored is { } s ? PersonNeedRules.Stored(s.Lines) : [],
            [.. WaitingForPerson(_store, teamId, team).Where(a => a.Deliverable == deliverable)], r => RequestOf(_store, teamId, r));
        var name = Ident.Show(keys, IdentKind.Deliverable, deliverable);
        var text = new StringBuilder();
        text.AppendLine(stored is null ? $"ok: deliverable {name} has no list yet."
            : lines.Any(l => l.Listed) ? $"ok: what deliverable {name} needs from the person:"
            : $"ok: the list of deliverable {name} says nothing is needed from the person.");
        foreach (var l in lines)
        {
            text.Append("- ").Append(l.Listed ? l.Key : "(not on your list)").Append(" [").Append(l.Kind).Append("] ").Append(l.State).Append(": ").Append(l.What);
            if (l.When is not null) text.Append(" (").Append(l.When).Append(')');
            if (l.Request is not null) text.Append(", request ").Append(l.Request);
            if (l.Cards.Count > 0) text.Append(", holds ").Append(string.Join(", ", l.Cards.Select(c => Ident.Show(keys, IdentKind.Card, c))));
            text.AppendLine();
        }
        if (lines.Any(l => l.Kind == "program" && l.Request is null && l.State == PersonNeedRules.Expected))
            text.AppendLine("Ask for a short trial run of each program now, while the person is likely there.");
        if (lines.Any(l => l.State == PersonNeedRules.Waiting))
            text.AppendLine("Something waits for the person: carry on with every card that is not held.");
        return text.ToString().TrimEnd();
    }
}
