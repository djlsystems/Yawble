using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;

namespace Yawble.Core.Link;

/// <summary>
/// org.summary's facts from the running app: the bus (teams, agents, run slots, deliverables, decisions), the board (cards and
/// the backlog item a deliverable came from), the asks waiting for the person (tool-call approvals, network and tool requests)
/// and the logs (warnings and errors of the last hour). It reads; it never changes anything, and it is read again and
/// again while a viewer watches, so its reads of the bus are the screens' reads, not under the bus gate (a team's uid
/// and key come with its summary). Never
/// read: the model usage log and the token counts on run records (no tokens, cost or usage in the summary).
/// </summary>
public sealed class AppOrgSummarySource(
    BusEngine bus,
    Board.BoardStore? board,
    Integrations.IntegrationService? integrations,
    Integrations.NetworkAskService? networkAsks,
    Integrations.ToolAskService? toolAsks,
    Logs.LogService? logs,
    Func<string?> label,
    DateTimeOffset startedAt,
    TimeProvider? clock = null) : IOrgSummarySource
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<OrgSummaryFacts> ReadAsync(CancellationToken ct)
    {
        var slots = await bus.RunSlotsForScreenAsync(ct).ConfigureAwait(false);
        var computer = new OrgComputer(Environment.MachineName, label(), CoreInfo.Version,
            System.Runtime.InteropServices.RuntimeInformation.OSDescription, startedAt, slots.Running, slots.Limit, slots.Queued);
        var teams = new List<OrgTeam>();
        var deliverables = new List<OrgDeliverable>();
        var shownFor = new List<(long Id, long TeamId, DateTimeOffset First)>();
        var asks = new List<OrgAsk>();
        // A script is a member of its team, not an agent: it is left out of the team's agents and counted as a script.
        var scriptMembers = await bus.ScriptMemberIdsForScreenAsync(ct).ConfigureAwait(false);
        // How each open deliverable stands, as the Deliverables page says it (every open one is on the page, whatever the limit).
        var statuses = (await bus.DeliverablesPageAsync(null, null, "open", 1, include: null, retros: false, ct).ConfigureAwait(false))
            .Rows.ToDictionary(r => r.Summary.Id, r => (r.Status, r.WaitingFor));
        // A team whose sync needs the person (as app.overview counts it): a member conflict the team is handling is not one.
        var syncNotes = bus.Repos is { } repos ? await repos.SyncNotesAsync(ct).ConfigureAwait(false) : [];
        foreach (var t in await bus.TeamsForScreenAsync(ct).ConfigureAwait(false))
        {
            var key = string.IsNullOrEmpty(t.Key) ? null : t.Key;
            var uid = string.IsNullOrEmpty(t.Uid) ? null : t.Uid;
            asks.AddRange(syncNotes.Where(s => s.TeamId == t.Id).Select(s => new OrgAsk("sync", t.Name, s.Note.Split('\n', 2)[0])));
            var cards = await bus.AgentCardsForScreenAsync(t.Id, ct).ConfigureAwait(false);
            teams.Add(new OrgTeam(t.Name, t.Paused, t.Archived, cards.Where(c => !scriptMembers.Contains(c.Member.Id)).Select(c => new OrgAgent(c.Member.Name, Role(c.Member), c.State,
                // A run the person stopped is reported as stopped, never as failed.
                c.LastRunFailed, c.State == "running" ? Doing(t.Name, c) : null,
                c.State == "running" ? ParseTime(c.RunStartedAt) : null, c.LastRunStopped,
                // The card's state already says why work waits; waitsFor goes with waits-for-run only.
                c.State == Bus.WaitStates.WaitsForRun ? c.WaitsFor : null, c.PausedForLimit, c.LimitResumesAt)).ToList(), t.DeliverableExpiryDays, t.Waiting, t.Scripts, uid, key));

            var decisions = await bus.OpenDecisionsForScreenAsync(t.Name, ct).ConfigureAwait(false);
            asks.AddRange(decisions.Select(d => new OrgAsk("decision", t.Name, Field(d, "question") ?? Field(d, "text") ?? "a decision")));
            var reports = await bus.LatestReportsAsync(t.Name, ct).ConfigureAwait(false);
            var failedOwners = cards.Where(c => c.State != "running" && c.LastRunFailed).Select(c => c.Member.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var w in await bus.DeliverablesForScreenAsync(t.Name, 50, ct, retros: false).ConfigureAwait(false))
            {
                shownFor.Add((w.Id, t.Id, w.StartedAt));
                var page = statuses.TryGetValue(w.Id, out var s) ? s : default;
                var state = StateOf(w, decisions.Any(d => d.CorrelationId == w.Id),
                    reports.Values.Any(r => r.CorrelationId == w.Id && r.Type == MessageTypes.Blocked), w.Owner is { } o && failedOwners.Contains(o), page.Status);
                var onBoard = board?.CardsOfDeliverable(w.Id) ?? [];
                var item = board?.ItemDispatchedAs(w.Id)
                    ?? (onBoard.Select(c => Board.BoardStore.ItemId(c.Item)).FirstOrDefault(i => i is not null) is { } id ? board?.Item(id) : null);
                deliverables.Add(new OrgDeliverable(w.Id, t.Name, w.Title, item?.Label, item?.Title, state,
                    onBoard.Count(c => c.Lane == "done"), onBoard.Count, w.StartedAt, w.LastAt, w.Owner, w.EndedAt, w.ExpiredAt, w.ExpiresAt, w.Time,
                    state == OrgSummary.WaitingOnWork ? page.WaitingFor ?? "pending" : null, key, StatusOf(w, page.Status)));
            }
            if (integrations is not null)
                asks.AddRange(integrations.Asks(t.Id, pendingOnly: true).Select(a => new OrgAsk("toolCall", t.Name, $"{a.Member}: {a.Integration} {string.Join(' ', a.Args)}".Trim())));
            if (networkAsks is not null)
                asks.AddRange(networkAsks.Asks(pendingOnly: true, teamId: t.Id).Select(a => new OrgAsk("network", t.Name, $"{a.MemberName}: {a.Host}")));
            if (toolAsks is not null)
                asks.AddRange(toolAsks.Asks(openOnly: true, teamId: t.Id).Select(a => new OrgAsk("tool", t.Name, $"{a.MemberName}: {a.Tool}")));
            if (bus.FolderAsks is { } folderAsks)
                asks.AddRange(folderAsks.Asks(openOnly: true, teamId: t.Id).Select(a => new OrgAsk("folder", t.Name, $"{a.MemberName}: folder {FolderName(a.Path)}")));
        }
        // Their keys, read once for all of them.
        var workKeys = await bus.DeliverableKeysForScreenAsync(shownFor, ct).ConfigureAwait(false);
        return new OrgSummaryFacts(computer, teams, [.. deliverables.Select(d => d with { WorkKey = workKeys.GetValueOrDefault(d.Id) })], asks, Problems());
    }

    /// <summary>A folder ask's title on the org dashboard: the folder's own name only, never the full path (it can name the person's account).</summary>
    internal static string FolderName(string path)
    {
        var trimmed = path.TrimEnd('\\', '/');
        var cut = trimmed.LastIndexOfAny(['\\', '/']);
        return cut < 0 ? trimmed : trimmed[(cut + 1)..];
    }

    /// <summary>Manager or Member, as the bus keeps it (the member's instructions are not sent).</summary>
    private static string Role(MemberRow m) =>
        string.Equals(m.Role, nameof(MemberRole.Manager), StringComparison.OrdinalIgnoreCase) ? nameof(MemberRole.Manager) : nameof(MemberRole.Member);

    /// <summary>What a running agent is doing: its open card on the board, else the status line it last gave.</summary>
    private string? Doing(string team, AgentCard c) =>
        board?.OpenCardOf(team, c.Member.Name) is { } card ? $"card {card.Id}: {card.Title}" : c.StatusLine;

    /// <summary>
    /// The Deliverables page's status of a deliverable, as its row shows it: an ended one says completed, closed or expired;
    /// an open one the page's status, or null when the page has none for it.
    /// </summary>
    internal static string? StatusOf(DeliverableSummary w, string? pageStatus) => w.State switch
    {
        "completed" => DeliverableStatuses.Completed,
        "closed" => DeliverableStatuses.Closed,
        "expired" => DeliverableStatuses.Expired,
        _ => pageStatus,
    };

    /// <summary>The summary's state of a deliverable (OrgSummary.DeliverableStates).</summary>
    /// <remarks>
    /// <paramref name="status"/>: the Deliverables page's status of an open one (DeliverableStatuses), so the cloud says what
    /// the window says: running only while a run is on it, waiting (waitingOnWork) while work is about to go on. Null (not
    /// on the page): from its busy list as before.
    /// </remarks>
    internal static string StateOf(DeliverableSummary w, bool askingThePerson, bool blocked, bool ownerFailed, string? status = null) => w.State switch
    {
        "completed" => OrgSummary.Completed,
        "closed" => OrgSummary.Closed,
        "expired" => OrgSummary.Expired,
        _ when askingThePerson || status == DeliverableStatuses.NeedsYou => OrgSummary.WaitingOnPerson,
        _ when status == DeliverableStatuses.Running => OrgSummary.Running,
        _ when status == DeliverableStatuses.Waiting => OrgSummary.WaitingOnWork,
        _ when status is not null => blocked ? OrgSummary.Blocked : ownerFailed ? OrgSummary.Failed : OrgSummary.NobodyWorking,
        _ when w.Busy.Count > 0 => OrgSummary.Running,
        _ when blocked => OrgSummary.Blocked,
        _ when w.Undeclared && ownerFailed => OrgSummary.Failed,
        _ when w.Undeclared => OrgSummary.NobodyWorking,
        // Open with a wake pending: someone is about to work it.
        _ => OrgSummary.Running,
    };

    /// <summary>The warnings and errors of the last hour, from the activity log and the app's own diagnostics.</summary>
    private List<OrgProblem> Problems()
    {
        var list = new List<OrgProblem>();
        if (logs is null) return list;
        var from = (_clock.GetUtcNow() - OrgSummary.ProblemsFor).ToString("O", CultureInfo.InvariantCulture);
        try
        {
            // Only the sources a problem comes from, each its own page: every audit entry is in the activity log too,
            // and a busy hour of them must not push a failed run out of the page.
            foreach (var row in ProblemSources.SelectMany(s => Rows(logs.Query(new Logs.LogQuery(Logs.LogSources.Activity, From: from,
                         Filters: new Dictionary<string, string> { ["source"] = s }, Limit: Logs.LogService.MaxPage)))))
            {
                var source = Str(row, "source") ?? "";
                var ev = Str(row, "event") ?? "";
                if (ProblemLevel(source, ev) is not { } level || ParseTime(Str(row, "at")) is not { } at) continue;
                list.Add(new OrgProblem(source, Str(row, "team"), Str(row, "member"), at, level, $"{ev}: {Str(row, "details")}".TrimEnd(' ', ':')));
            }
            foreach (var row in Rows(logs.Query(new Logs.LogQuery(Logs.FileLogs.Diagnostics.Id, From: from, Limit: Logs.LogService.MaxPage))))
            {
                var text = Str(row, "text") ?? "";
                if (DiagnosticLevel(text) is not { } level || ParseTime(Str(row, "at")) is not { } at) continue;
                list.Add(new OrgProblem("Diagnostics", null, null, at, level, $"{Str(row, "origin") ?? "core"}: {text}"));
            }
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            // The summary still answers without its problems.
        }
        return list;
    }

    /// <summary>The activity log's sources <see cref="ProblemLevel"/> reads.</summary>
    private static readonly string[] ProblemSources = ["Runs", "Network"];

    /// <summary>An activity row's level: a run that failed is an error; one cut short, and a refused network call, a warning. Model usage is never read.</summary>
    internal static string? ProblemLevel(string source, string ev) => source switch
    {
        "Runs" when ev is "run failed" or "run start_failed" or "run credential" => "error",
        "Runs" when ev is "run timeout" or "run interrupted" => "warning",
        "Network" when Has(ev, "denied") || Has(ev, "refused") || Has(ev, "unauthorized") => "warning",
        _ => null,
    };

    /// <summary>A diagnostics line's level, from its words: error, exception or failed; else warning or "could not".</summary>
    internal static string? DiagnosticLevel(string text) =>
        Has(text, "error") || Has(text, "exception") || Has(text, "failed") ? "error"
        : Has(text, "warning") || Has(text, "warn:") || Has(text, "could not") ? "warning"
        : null;

    private static bool Has(string text, string word) => text.Contains(word, StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<JsonObject> Rows(JsonObject page) => (page["rows"] as JsonArray ?? []).OfType<JsonObject>();

    private static string? Str(JsonObject row, string key) => row[key] is JsonValue v ? v.ToString() : null;

    private static DateTimeOffset? ParseTime(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    private static string? Field(Message m, string field)
    {
        try
        {
            return JsonNode.Parse(m.Payload) is JsonObject o && o[field] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
