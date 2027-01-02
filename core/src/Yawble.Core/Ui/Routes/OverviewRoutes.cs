using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Teams;
using static Yawble.Core.Ui.Routes.RouteResults;

namespace Yawble.Core.Ui.Routes;

/// <summary>app.overview: every team, the run slots, and what waits for the person, as the window's frame polls it.</summary>
internal sealed partial class OverviewRoutes(BusEngine bus)
{
    /// <summary>Other things that need the person, counted in app.overview's needsYou (the doctor's failing checks).</summary>
    public Func<int>? ExtraNeedsYou { get; set; }

    /// <summary>More things waiting for the person, for the bell's list: when each was asked, its kind, a short title and its team's name.</summary>
    public Func<IEnumerable<(DateTimeOffset At, string Kind, string Title, string? Team)>>? ExtraAlerts { get; set; }

    /// <summary>
    /// Things that happened and need no answer (a finished export or import), for the bell's notifications: its kind (one of
    /// <see cref="InfoKinds"/>), id, fingerprint, outcome ("done" or "failed"), a title, its team's name and when. They are never counted in
    /// needsYou and never named as newest.
    /// </summary>
    public Func<IEnumerable<Notice>>? ExtraNotices { get; set; }

    /// <summary>One notification that needs no answer.</summary>
    public sealed record Notice(DateTimeOffset At, string Kind, string Title, string? Team, string Id, string Fingerprint, string Outcome);

    /// <summary>
    /// Whether this core publishes <see cref="Ui.ChangeEvents"/>. app.overview then says changeEvents: true, and a
    /// screen that hears it reads on those events and polls slowly; without it a screen polls as fast as it does for a
    /// core that sends none.
    /// </summary>
    public bool ChangeEvents { get; set; }

    /// <summary>How bus.openPath opens a checked path on this computer (the shell's default when null). Tests set a recording one.</summary>
    public Func<string, CancellationToken, Task>? PathOpener { get; set; }

    /// <summary>This area's routes, each with whether it reads or changes.</summary>
    internal void Register(RouteTable routes)
    {
        routes.Read("app.overview", async (p, ct) => await OverviewAsync(ct));
        // The bell: { kind, id, fingerprint, opened? } hides an ask until its fingerprint changes (a new stall, conflict
        // or warning shows again). It approves, denies and answers nothing. alerts.dismissed lists what is kept:
        // [{ kind, id, fingerprint }]. An info kind (a finished export or import) is closed for good: without opened it is
        // taken off the Teams page too and nothing is kept; with opened: true (the person clicked it) the dismissal is kept
        // and the Teams page row stays.
        routes.Change("alerts.dismiss", async (p, ct) =>
        {
            var d = await bus.DismissAlertAsync(p.OneOf("kind", BusStore.DismissableKinds), AlertId(p), p.OptStr("fingerprint") ?? "", p.Flag("opened"), ct);
            return new JsonObject { ["kind"] = d.Kind, ["id"] = d.Id, ["fingerprint"] = d.Fingerprint };
        });
        routes.Read("alerts.dismissed", async (p, ct) =>
            new JsonArray([.. (await bus.AlertDismissalsAsync(ct)).Select(d => (JsonNode)new JsonObject { ["kind"] = d.Kind, ["id"] = d.Id, ["fingerprint"] = d.Fingerprint })]));
        // The stalled and blocked-on-the-person Needs you entries, oldest first: { entries: [...] } (entry shapes: StalledEntry, BlockedEntry).
        routes.Read("app.needsYou", async (p, ct) =>
        {
            var waits = await bus.LimitWaitsAsync(ct);
            var entries = new JsonObject
            {
                ["entries"] = new JsonArray([.. bus.StallRaises().Where(s => !waits.Any(w => w.Deliverable == s.Deliverable)).Select(s => StalledEntry(s, bus.StalledNow()))
                    .Concat(bus.BlockedOnPersonNow().Select(b => BlockedEntry(b)))
                    .OrderBy(e => e["at"]!.GetValue<string>(), StringComparer.Ordinal)]),
            };
            (await Wire.ReadAsync(bus, ct)).Rename(entries);
            return (JsonNode?)entries;
        });
        // What the open deliverables will need from the person and what waits now ({teamId?}; none: every team). Reads only:
        // a waiting line is answered through the method that answers its request.
        routes.Read("needs.outlook", async (p, ct) => await OutlookAsync(p.OptLong("teamId"), ct));
        // The person's reply to a deliverable blocked on them: tells the team's Manager in that deliverable. {teamId, deliverable, text}.
        routes.Change("bus.replyBlocked", async (p, ct) =>
        {
            var teams = await bus.TeamsAsync(ct);
            var team = teams.FirstOrDefault(t => t.Id == p.Long("teamId"))?.Name ?? throw new RpcException("not_found", "no such team");
            var sent = await bus.ReplyToBlockedAsync(team, p.Long("deliverable"), p.Str("text"), ct);
            var wire = await Wire.ReadAsync(bus, ct);
            var teamId = p.Long("teamId");
            return new JsonObject
            {
                ["seq"] = wire.Shown(teamId, IdentKind.Message, sent.Seq),
                ["deliverable"] = sent.CorrelationId is { } d ? wire.Shown(teamId, IdentKind.Deliverable, d) : null,
            };
        });
        // Opens a file or folder an entry names (its path) on this computer: {teamId, path} -> {opened: true, path}. Only inside
        // the team's documents and repository folders; '..', a link, a device form and a program or script are refused.
        routes.Change("bus.openPath", async (p, ct) =>
        {
            var team = (await bus.TeamsAsync(ct)).FirstOrDefault(t => t.Id == p.Long("teamId"))?.Name ?? throw new RpcException("no_such_team", "no such team");
            var repos = bus.Repos ?? throw new RpcException("unavailable", "opening a file needs the app's data folder");
            var full = OpenPathRules.Resolve(p.Str("path"),
                [new Teams.TeamDocuments(repos).Root(team), repos.DefaultRepoPath(team), repos.ClonePathFor(team)]);
            await (PathOpener ?? OpenPathRules.OpenWithShell)(full, ct);
            return new JsonObject { ["opened"] = true, ["path"] = full };
        });
        // The Teams list's tile size, kept on this computer so the window and the cloud's remote view (whose opaque
        // origin keeps no localStorage) show the same: { size: { w, h } | null }. { w, h } keeps a size, { reset: true }
        // forgets it; both answer what is kept now.
        routes.Read("app.teamTiles", async (p, ct) => TeamTiles(await bus.TeamTilesAsync(ct)));
        routes.Change("app.setTeamTiles", async (p, ct) =>
            TeamTiles(await bus.SetTeamTilesAsync(p.Flag("reset") ? null : new TeamTileSize(p.Int("w"), p.Int("h")), ct)));
        // The Teams page's view, kept on this computer for the same reason: { view: 'tiles' | 'details' }, tiles when
        // none is kept. { view } keeps one (exactly 'tiles' or 'details'; anything else is refused) and answers it.
        routes.Read("app.teamsView", async (p, ct) => new JsonObject { ["view"] = await bus.TeamsViewAsync(ct) });
        routes.Change("app.setTeamsView", async (p, ct) =>
            new JsonObject { ["view"] = await bus.SetTeamsViewAsync(p.OneOf("view", BusStore.TeamsViews), ct) });
        // The Teams page's table sort, kept likewise: { sort: { key, dir } | null }, null when none is chosen (the order
        // given). { sort: { key, dir } } keeps one (key exactly name, state, running, queued or last; dir exactly asc or
        // desc), { sort: null } forgets it; anything else is refused. Both answer what is kept now.
        routes.Read("app.teamsSort", async (p, ct) => TeamsSortAnswer(await bus.TeamsSortAsync(ct)));
        routes.Change("app.setTeamsSort", async (p, ct) => TeamsSortAnswer(await bus.SetTeamsSortAsync(TeamsSortArg(p), ct)));
        // The member list's view, one setting for every team's member list, kept on this computer for the same reason:
        // { view: 'tiles' | 'details' }, tiles when none is kept. { view } keeps one (exactly 'tiles' or 'details';
        // anything else is refused) and answers it.
        routes.Read("app.membersView", async (p, ct) => new JsonObject { ["view"] = await bus.MembersViewAsync(ct) });
        routes.Change("app.setMembersView", async (p, ct) =>
            new JsonObject { ["view"] = await bus.SetMembersViewAsync(p.OneOf("view", BusStore.MembersViews), ct) });
        // The member list's table sort, kept likewise (one setting, not one per team): { sort: { key, dir } | null },
        // null when none is chosen (the order given). { sort: { key, dir } } keeps one (key exactly name, role, report,
        // agent, status or activity; dir exactly asc or desc), { sort: null } forgets it; anything else is refused.
        // Both answer what is kept now.
        routes.Read("app.membersSort", async (p, ct) => MembersSortAnswer(await bus.MembersSortAsync(ct)));
        routes.Change("app.setMembersSort", async (p, ct) => MembersSortAnswer(await bus.SetMembersSortAsync(MembersSortArg(p), ct)));
    }

    /// <summary>A notification's id: text or a whole number (a question's seq), kept as text.</summary>
    private static string AlertId(RpcArgs p) => p["id"] switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) && s.Length > 0 => s,
        JsonValue v when v.TryGetValue<long>(out var n) => n.ToString(System.Globalization.CultureInfo.InvariantCulture),
        _ => throw new RpcException(ArgErrors.BadParams, "id is required"),
    };

    private static JsonObject TeamsSortAnswer(TeamsTableSort? s) =>
        new() { ["sort"] = s is null ? null : new JsonObject { ["key"] = s.Key, ["dir"] = s.Dir } };

    /// <summary>app.setTeamsSort's sort: required, null (forget) or an object with an exact key and dir.</summary>
    private static TeamsTableSort? TeamsSortArg(RpcArgs p)
    {
        if (p.Object is not { } o || !o.ContainsKey("sort")) throw new RpcException(ArgErrors.BadParams, "sort is required (null for none)");
        return p["sort"] switch
        {
            null => null,
            JsonObject s => new TeamsTableSort(new RpcArgs(s).OneOf("key", BusStore.TeamsSortKeys), new RpcArgs(s).OneOf("dir", BusStore.TeamsSortDirs)),
            _ => throw new RpcException(ArgErrors.BadParams, "sort must be { key, dir } or null"),
        };
    }

    private static JsonObject MembersSortAnswer(MembersTableSort? s) =>
        new() { ["sort"] = s is null ? null : new JsonObject { ["key"] = s.Key, ["dir"] = s.Dir } };

    /// <summary>app.setMembersSort's sort: required, null (forget) or an object with an exact key and dir.</summary>
    private static MembersTableSort? MembersSortArg(RpcArgs p)
    {
        if (p.Object is not { } o || !o.ContainsKey("sort")) throw new RpcException(ArgErrors.BadParams, "sort is required (null for none)");
        return p["sort"] switch
        {
            null => null,
            JsonObject s => new MembersTableSort(new RpcArgs(s).OneOf("key", BusStore.MembersSortKeys), new RpcArgs(s).OneOf("dir", BusStore.MembersSortDirs)),
            _ => throw new RpcException(ArgErrors.BadParams, "sort must be { key, dir } or null"),
        };
    }

    private static JsonObject TeamTiles(TeamTileSize? s) =>
        new() { ["size"] = s is null ? null : new JsonObject { ["w"] = s.W, ["h"] = s.H } };

    /// <summary>
    /// needs.outlook: { at, waiting, expected, unlisted, teams: [{ teamId, team, deliverables: [{ deliverable, title, item,
    /// listed, updatedAt, lines }], other }] }. A line: { key, kind, what, when, state, ask: { kind, id }|null, since,
    /// cards: [{ card, title }] }.
    /// </summary>
    private async Task<JsonNode?> OutlookAsync(long? teamId, CancellationToken ct)
    {
        var wire = await Wire.ReadAsync(bus, ct);
        var teams = await bus.PersonNeedsForScreenAsync(teamId, ct);
        if (teamId is { } asked && wire.Uid(asked) is null) throw new RpcException("no_such_team", "there is no such team");
        var board = bus.Board;
        int waiting = 0, expected = 0, unlisted = 0;

        JsonArray Lines(long team, IReadOnlyList<PersonNeedShown> lines)
        {
            var keys = new HashSet<string>(lines.Where(l => l.Key is not null).Select(l => l.Key!), StringComparer.Ordinal);
            var shown = new JsonArray();
            foreach (var l in lines)
            {
                if (l.State == PersonNeedRules.Waiting) waiting++;
                else if (l.State == PersonNeedRules.Expected) expected++;
                // The id exactly as the method that answers it takes it.
                JsonNode? id = l.Ask?.AskKind switch
                {
                    null => null,
                    "question" => wire.Shown(team, IdentKind.Message, l.Ask.AskId),
                    "blocked" => wire.Shown(team, IdentKind.Deliverable, l.Ask.AskId),
                    _ => JsonValue.Create(l.Ask.AskId),
                };
                var key = l.Key;
                if (key is null)
                {
                    var made = $"{l.Ask!.AskKind}-{id!.ToString()}".ToLowerInvariant();
                    key = made;
                    for (var n = 2; !keys.Add(key); n++) key = $"{made}-{n}";
                }
                shown.Add(new JsonObject
                {
                    ["key"] = key,
                    ["kind"] = l.Kind,
                    ["what"] = l.What,
                    ["when"] = l.When,
                    ["state"] = l.State,
                    ["ask"] = l.Ask is null ? null : new JsonObject { ["kind"] = l.Ask.AskKind, ["id"] = id },
                    ["since"] = l.Since is { } since ? Iso(since) : null,
                    ["cards"] = new JsonArray([.. l.Cards.Select(c => (JsonNode)new JsonObject { ["card"] = wire.Shown(team, IdentKind.Card, c), ["title"] = board?.Card(c)?.Title ?? "" })]),
                });
            }
            return shown;
        }

        var rows = new JsonArray();
        foreach (var t in teams)
        {
            var deliverables = new JsonArray();
            foreach (var d in t.Deliverables)
            {
                if (!d.Listed) unlisted++;
                deliverables.Add(new JsonObject
                {
                    ["deliverable"] = wire.Shown(t.TeamId, IdentKind.Deliverable, d.Deliverable),
                    ["title"] = d.Title,
                    ["item"] = board?.ItemLabelOfDeliverable(d.Deliverable),
                    ["listed"] = d.Listed,
                    ["updatedAt"] = d.UpdatedAt,
                    ["lines"] = Lines(t.TeamId, d.Lines),
                });
            }
            rows.Add(new JsonObject { ["teamId"] = wire.Uid(t.TeamId), ["team"] = t.Team, ["deliverables"] = deliverables, ["other"] = Lines(t.TeamId, t.Other) });
        }
        return new JsonObject
        {
            ["at"] = Iso(DateTimeOffset.UtcNow),
            ["waiting"] = waiting,
            ["expected"] = expected,
            ["unlisted"] = unlisted,
            ["teams"] = rows,
        };
    }

    private async Task<JsonNode?> OverviewAsync(CancellationToken ct)
    {
        // The team list's waiting counts and the questions counted here come from the same read of the open questions.
        var (teams, openByTeam) = await bus.TeamsOverviewAsync(ct);
        var needsYou = 0;
        var newest = new List<NeedsYouItem>(); // the OS notification names the newest thing waiting and its team
        foreach (var t in teams)
        {
            if (!openByTeam.TryGetValue(t.Name, out var open)) continue;
            needsYou += open.Count;
            foreach (var d in open)
                newest.Add(new(d.OccurredAt, "question", Bus.DecisionAsk.Read(d.Payload).Headline, t.Name, d.Seq.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }
        needsYou += bus.Integrations?.PendingCount() ?? 0; // calls waiting for the person's approval
        NewestAsks(newest, teams);
        foreach (var (at, kind, title, team) in ExtraAlerts?.Invoke() ?? []) newest.Add(new(at, kind, title, team, kind == "action" ? $"{kind}:{team}:{title}" : $"{kind}:{team}", title)); // actions of one team stay apart
        var networkAsks = bus.NetworkAsks?.PendingCount() ?? 0; // hosts agents were refused, waiting for the person (network.asks)
        needsYou += networkAsks;
        var toolAsks = bus.ToolAsks?.PendingCount() ?? 0; // tools agents asked the person to install (tools.asks)
        needsYou += toolAsks;
        var folderAsks = bus.FolderAsks?.PendingCount() ?? 0; // folders agents asked to read or write (folder.asks)
        needsYou += folderAsks;
        var releaseChecks = bus.ReleaseChecklist?.OpenCount() ?? 0; // release setup checklists not all ok (teams.releaseChecklists)
        needsYou += releaseChecks;
        // Connections a service refused (needs reconnect): only the count here; names and reasons come from
        // integrations.connectionAttention, which the Cloud Link refuses like every integrations.connection* method.
        var reconnect = bus.Integrations?.ConnectionsNeedingReconnect().Count ?? 0;
        needsYou += reconnect;
        // A team whose sync needs the person: its branch could not be brought up to its base, a fetch-back failed, or a
        // member's conflict was escalated. One item per team, in the bell too.
        var syncNotes = bus.Repos is { } repos ? await repos.SyncNotesAsync(ct) : [];
        needsYou += syncNotes.Count;
        foreach (var s in syncNotes) newest.Add(new(s.At, "sync", s.Note.Split('\n', 2)[0], s.Team, s.Team, s.Note));
        // Deliverables the stall watcher raised to the person ("Team X: deliverable N stalled"), until something moves in them.
        // A limit wait that ends by itself is a pause, not the person's move: a stall raised in a deliverable that waits on it is left out.
        var limitWaits = await bus.LimitWaitsAsync(ct);
        var stalls = bus.StallRaises().Where(s => !limitWaits.Any(w => w.Deliverable == s.Deliverable)).ToList();
        needsYou += stalls.Count;
        // The bell names the deliverable (the team shows beside it, once); a raise without a title keeps its own line.
        foreach (var s in stalls) newest.Add(new(s.At, "stalled", s.DeliverableTitle.Length > 0 ? $"{s.DeliverableTitle} (stalled)" : s.Title, s.Team, $"{s.TeamId}/{s.Deliverable}", s.At.ToString("O", System.Globalization.CultureInfo.InvariantCulture)));
        // A Manager or member blocked on the person (the ask, files to review, a reply): one entry per deliverable.
        var blocked = bus.BlockedOnPersonNow();
        needsYou += blocked.Count;
        // With a sentence the bell reads it whole (up to 160); without one, the deliverable and the first line of the ask, cut at 120.
        // A deliverable with a list of its needs shows one entry for all that waits in it (see ApprovalListKind).
        var lists = await FoldListsAsync(newest, blocked, ct);
        needsYou += lists.Change;
        foreach (var b in blocked.Where(b => !lists.Blocked.Contains(b.Deliverable)))
            newest.Add(b.Sentence is { Length: > 0 } sentence
                ? new(b.At, NeedsYouRules.BlockedKind, sentence, b.Team, Limit: Bus.BusEngine.BlockedSentenceMaxChars)
                : new(b.At, NeedsYouRules.BlockedKind, $"{b.DeliverableTitle}: {b.Ask.Split('\n', 2)[0].TrimEnd('\r')}", b.Team));
        // Deliverables declared complete with a card left out of Done ("Deliverable N completed but card M ... is still
        // In Progress"), one each, until the card is moved to Done or worked again.
        IReadOnlyList<Board.LeftOutEntry> leftOut;
        try { leftOut = bus.Board?.LeftOutEntries() ?? []; }
        catch (Microsoft.Data.Sqlite.SqliteException) { leftOut = []; }
        needsYou += leftOut.Count;
        var why = leftOut.Count > 0 ? await bus.Board!.LeftOutWhyAsync(ct) : null;
        foreach (var l in leftOut)
            newest.Add(new(l.At, LeftOutKind, l.Title, l.Team, $"{l.Team}/{l.Deliverable}", string.Join(",", l.Cards.Select(c => c.Id).Order()), l.Cards.Count > 0 ? l.Cards.Min(c => c.Id) : null,
                Cards: [.. l.Cards.OrderBy(c => c.Id).Select(c => (c.Id, why!(c)))]));
        // Failing health checks (Settings > Health). The doctor's Connections check reports needs_reconnect as a WARN,
        // so it is not counted twice with the line above.
        needsYou += ExtraNeedsYou?.Invoke() ?? 0;
        // A dismissed notification with the same fingerprint is hidden and not counted; a changed fingerprint shows it again.
        var dismissed = await bus.AlertDismissalsAsync(ct);
        if (dismissed.Count > 0)
        {
            var hidden = newest.Where(n => n.List is not null ? ListDismissed(dismissed, n) : HiddenWhenDismissed.Contains(n.Kind)
                && dismissed.Any(d => d.Kind == n.Kind && d.Id == n.Id && d.Fingerprint == n.Fingerprint)).ToList();
            foreach (var h in hidden) newest.Remove(h);
            needsYou = Math.Max(0, needsYou - hidden.Count);
            stalls = [.. stalls.Where(s => !hidden.Any(h => h.Kind == "stalled" && h.Id == $"{s.TeamId}/{s.Deliverable}"))];
        }
        // Notifications that need no answer: listed after the asks, never counted in needsYou and never the newest. A kept
        // dismissal (the person opened it) closes one for good: its id is unique, so the fingerprint is not compared.
        var notices = (ExtraNotices?.Invoke() ?? [])
            .Where(n => !dismissed.Any(d => d.Kind == n.Kind && d.Id == n.Id))
            .Select(n => new NeedsYouItem(n.At, n.Kind, n.Title, n.Team, n.Id, n.Fingerprint, Outcome: n.Outcome))
            .Concat(lists.Quiet.Where(q => !ListDismissed(dismissed, q)))
            .OrderByDescending(n => n.At).ToList();
        var listed = newest.OrderByDescending(n => n.At).Take(50).Concat(notices.Take(50)).OrderByDescending(n => n.At).ToList(); // an info item never pushes an ask out of the 50 rows
        var overview = new JsonObject
        {
            ["slots"] = S(await bus.RunSlotsForScreenAsync(ct)),
            // The heavy-work lease: who holds it for what since when, and who waits (the Monitor's "Heavy work" line).
            ["heavy"] = S(await bus.LeaseSnapshotAsync(ct)),
            ["teams"] = S(teams),
            // Open questions waiting on the person, across every team (the tray and the window's badge).
            ["needsYou"] = needsYou,
            ["needsReconnect"] = reconnect,
            ["networkAsks"] = networkAsks,
            ["toolAsks"] = toolAsks,
            ["folderAsks"] = folderAsks,
            ["releaseChecks"] = releaseChecks,
            // Deliverables raised as stalled: { team, teamId, deliverable, at, title }, oldest first ([] when none).
            // Each also carries deliverableTitle, why (one sentence), expiresAt, nudgedAt and actions: see NeedsYouEntries.
            ["stalls"] = new JsonArray([.. stalls.Select(s => StalledEntry(s, bus.StalledNow()))]),
            // Deliverables a Manager or member is blocked on the person for: see NeedsYouEntries ([] when none).
            ["blocked"] = new JsonArray([.. blocked.Select(b => BlockedEntry(b))]),
            // The bell's notifications not dismissed (finished exports and imports): they need no answer and are not in needsYou.
            ["notifications"] = notices.Count,
            // Each question and request waiting for the person, newest first (at most 50), and after them up to 50 notifications
            // that need no answer: { kind, id, fingerprint, title, team, teamId, at, info, outcome }. info is true for those
            // notifications; outcome is "done" or "failed" for them and null for the rest. The window's bell lists them and marks their teams.
            ["alerts"] = new JsonArray([.. listed.Select(n => (JsonNode)WithList(new JsonObject
            {
                ["kind"] = n.Kind,
                ["id"] = n.Id,
                ["fingerprint"] = n.Fingerprint,
                ["info"] = IsInfo(n.Kind) || n.List is { Waiting: 0 },
                ["outcome"] = n.Outcome,
                // A failed export or import shows its reason only here, so its line is not cut short.
                ["title"] = n.Shown,
                ["team"] = n.Team,
                // The card a "card" alert is about (the lowest when several are left out); null for every other kind.
                ["cardId"] = n.CardId,
                // A "card" alert's cards still left out, lowest first: { id, why }; null for every other kind.
                ["cards"] = n.Cards is null ? null : new JsonArray([.. n.Cards.Select(c => (JsonNode)new JsonObject { ["id"] = c.Id, ["why"] = c.Why })]),
                ["teamId"] = n.Team is null ? null : teams.FirstOrDefault(t => string.Equals(t.Name, n.Team, StringComparison.OrdinalIgnoreCase))?.Uid,
                ["at"] = n.At.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            }, n.List))]),
            // The newest question or request waiting for the person: { kind, title, team, at }; null when none has a time (or none waits).
            ["newest"] = newest.OrderByDescending(n => n.At).FirstOrDefault() is { } top
                ? new JsonObject { ["kind"] = top.Kind, ["title"] = top.Shown, ["team"] = top.Team, ["cardId"] = top.CardId, ["at"] = top.At.ToString("O", System.Globalization.CultureInfo.InvariantCulture) }
                : null,
            // The host tasks running (oldest first) and then queued (in queue order): { task, team, teamId, runId, startedAt,
            // script, state, values, requestedBy, member, deliverable, waitsFor }. Restart, update and Quit would cut them
            // off, so the window names them first. [] with no host tasks on this computer; null (the key still sent) when
            // they could not be read.
            ["hostTasks"] = HostTasksRunning(),
        };
        // Each team row's stall: the deliverable of it stalled longest, { deliverable, stalledSince, nudges, raised, count }; null when none is.
        var shown = bus.StallsNow();
        // Every team row says whether the organization's Kill Switch holds the teams paused (the team page's held line reads it).
        var killHeld = await bus.KillHeldForScreenAsync(ct);
        // A team row names the team by its uid (also as id, the name the window reads it by) and key; the integer id stays inside the database. A call takes the uid or the old whole number in teamId.
        foreach (var row in overview["teams"]!.AsArray().OfType<JsonObject>())
        {
            row["killHeld"] = killHeld;
            if (row["id"] is JsonValue id && id.TryGetValue<long>(out var teamId))
            {
                row["stall"] = StallJson.OfTeam(shown, teamId);
                // Members a usage or rate limit holds whose wait ends by itself: { resumesAt (UTC instant, the latest), resetKnown,
                // agent, members: [names] }; null when none. It never adds to waitingOnYou. The person may still switch the
                // team's agent or resume now.
                var mine = limitWaits.Where(w => w.TeamId == teamId).ToList();
                row["limitWait"] = mine.Count == 0 ? null : new JsonObject
                {
                    ["resumesAt"] = mine.Max(w => w.Until).UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                    ["resetKnown"] = mine.All(w => w.ResetKnown),
                    ["agent"] = mine.OrderByDescending(w => w.Until).First().Agent,
                    ["members"] = new JsonArray([.. mine.Select(w => (JsonNode)JsonValue.Create(w.Member)!)]),
                };
                // The team header and the bell's "Waiting on you": a question, a blocked report or a raised stall is the person's move.
                row["waitingOnYou"] = blocked.Any(b => b.TeamId == teamId) || stalls.Any(s => s.TeamId == teamId)
                    || (row["name"] is JsonValue nm && nm.TryGetValue<string>(out var teamName) && openByTeam.TryGetValue(teamName, out var qs) && qs.Count > 0);
            }
            // The uid is the id a call names the team by; a team without one keeps its whole number, which a call still accepts.
            if (row["uid"] is JsonValue uidValue && uidValue.TryGetValue<string>(out var uidText) && uidText.Length > 0) row["id"] = uidValue.DeepClone();
        }
        // What waits for the person and what runs names its team by uid and its deliverable, card and run by identifier.
        var wire = await Wire.ReadAsync(bus, ct);
        foreach (var name in new[] { "stalls", "blocked", "alerts", "newest" }) wire.Rename(overview[name]);
        wire.Rename(overview["hostTasks"], Teams.IdentKind.HostTaskRun);
        // This core tells the screens when to read again (teams.changed, overview.changed).
        if (ChangeEvents) overview["changeEvents"] = true;
        return overview;
    }

    /// <summary>
    /// The host task runs running now, oldest first; empty with no host tasks on this computer. Null when the database
    /// cannot be read: not knowing is not "none running", so a screen waiting for the tasks to end does not go ahead.
    /// </summary>
    private JsonArray? HostTasksRunning()
    {
        IReadOnlyList<Tasks.RunningTaskRun> running;
        try { running = bus.Integrations?.HostTasks?.Service.Store.ActiveRuns() ?? []; }
        catch (Microsoft.Data.Sqlite.SqliteException) { return null; }
        return new JsonArray([.. running.Select(r => (JsonNode)new JsonObject
        {
            ["task"] = r.Task,
            ["team"] = r.Team,
            ["teamId"] = r.Team is null ? null : r.TeamId,
            ["runId"] = r.RunId,
            ["startedAt"] = Utc(r.StartedAt),
            ["script"] = r.Script,
            // running | queued; a queued run's startedAt is when it was queued and waitsFor the run ahead of it.
            ["state"] = r.State,
            ["values"] = Tasks.HostTaskRpc.ValuesNode(r.Values),
            ["requestedBy"] = r.RequestedBy,
            ["member"] = r.Member,
            ["deliverable"] = r.Deliverable,
            ["waitsFor"] = r.WaitsFor,
            // A request waiting on another run instead of running itself ({runId, relation, commit, coveringCommit}), as tasks.runs says it; null otherwise.
            ["coveredBy"] = Tasks.HostTaskRpc.CoveredByJson(r),
            // A request that was covered and then runs on its own: why; null otherwise.
            ["coverNote"] = r.CoverNote,
        })]);
    }

    /// <summary>A folded entry's own fields, on that kind alone: { deliverable, waiting, expected, asks: [{ kind, id, title, at }] }.</summary>
    private static JsonObject WithList(JsonObject alert, ApprovalList? list)
    {
        if (list is null) return alert;
        alert["deliverable"] = list.Deliverable;
        alert["waiting"] = list.Waiting;
        alert["expected"] = list.Expected;
        alert["asks"] = new JsonArray([.. list.Asks.Select(a => (JsonNode)new JsonObject { ["kind"] = a.Kind, ["id"] = a.Id, ["title"] = a.Shown, ["at"] = Iso(a.At) })]);
        return alert;
    }

    private static string Iso(DateTimeOffset t) =>t.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// A stalled deliverable's Needs you entry: { kind: 'stalled', team, teamId, deliverable, deliverableTitle, at, why,
    /// expiresAt|null, nudgedAt|null, stalledSince|null, title (the raise's own line, "Team X: deliverable N stalled"), actions }.
    /// why names no time: nudgedAt and stalledSince (ISO, UTC; from <paramref name="stalled"/>, null when it is not there) are
    /// the instants, shown in the viewer's zone. actions are
    /// nudge (bus.nudgeDeliverable {teamId, deliverable, note?}), extend (bus.deliverableExtend {teamId, deliverable}), close
    /// (bus.closeDeliverable {teamId, deliverable, reason?}) and open (the deliverable's page).
    /// </summary>
    internal static JsonObject StalledEntry(StallRaise s, IReadOnlyDictionary<long, DateTimeOffset>? stalled = null) => new()
    {
        ["kind"] = NeedsYouRules.StalledKind,
        ["team"] = s.Team,
        ["teamId"] = s.TeamId,
        ["deliverable"] = s.Deliverable,
        ["deliverableTitle"] = s.DeliverableTitle,
        ["at"] = Iso(s.At),
        ["why"] = s.Why,
        ["expiresAt"] = s.ExpiresAt is { } e ? Iso(e) : null,
        ["nudgedAt"] = s.NudgedAt is { } n ? Iso(n) : null,
        ["stalledSince"] = stalled is not null && stalled.TryGetValue(s.Deliverable, out var since) ? Iso(since) : null,
        ["title"] = s.Title,
        ["path"] = null,
        ["actions"] = NeedsYouRules.ActionsJson(NeedsYouRules.StalledActions),
    };

    /// <summary>
    /// A blocked-on-the-person Needs you entry: { kind: 'blocked', team, teamId, deliverable, deliverableTitle, member, ask,
    /// sentence (one plain line for the person; null for an older report), closes ([{ deliverable, title }]: the open
    /// deliverables the person is asked to close, [] when none), links (files and web links named in the ask), at, actions }. actions are reply (bus.replyBlocked {teamId, deliverable,
    /// text}: tells the Manager) and open.
    /// </summary>
    internal static JsonObject BlockedEntry(BlockedOnPerson b) => new()
    {
        ["kind"] = NeedsYouRules.BlockedKind,
        ["team"] = b.Team,
        ["teamId"] = b.TeamId,
        ["deliverable"] = b.Deliverable,
        ["deliverableTitle"] = b.DeliverableTitle,
        ["member"] = b.Member,
        ["ask"] = b.Ask,
        ["sentence"] = b.Sentence,
        ["closes"] = new JsonArray([.. (b.Closes ?? []).Select(c => (JsonNode)new JsonObject { ["deliverable"] = c.Deliverable, ["title"] = c.Title })]),
        ["links"] = new JsonArray([.. b.Links.Select(l => (JsonNode)JsonValue.Create(l)!)]),
        ["path"] = NeedsYouRules.FirstFile(b.Links),
        ["at"] = Iso(b.At),
        ["requests"] = new JsonArray([.. (b.RequestIds ?? []).Select(r => (JsonNode)JsonValue.Create(r)!)]),
        ["hint"] = b.Hint,
        ["actions"] = NeedsYouRules.ActionsJson(NeedsYouRules.BlockedActions),
    };

    /// <summary>A stored time as ISO 8601 in UTC ("…Z"); as stored when it does not read as a time.</summary>
    private static string Utc(string at) =>
        DateTimeOffset.TryParse(at, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var when)
            ? when.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture)
            : at;

    /// <summary>The alert kind of a deliverable completed with a card left out of Done.</summary>
    internal const string LeftOutKind = "card";

    /// <summary>The alert kind of a finished background export or import (done or failed) not yet dismissed.</summary>
    internal const string PackageKind = "package";

    /// <summary>One thing waiting for the person: Id names it for alerts.dismiss, Fingerprint changes when it is new again.</summary>
    private sealed record NeedsYouItem(DateTimeOffset At, string Kind, string Title, string? Team, string Id = "", string Fingerprint = "", long? CardId = null, string? Outcome = null, IReadOnlyList<(long Id, string Why)>? Cards = null, int Limit = 120, ApprovalList? List = null)
    {
        /// <summary>The title as the bell shows it: cut at Limit (a failed export or import keeps 400), with an ellipsis.</summary>
        public string Shown => Title.Length <= Cut ? Title : Title[..Cut] + "…";
        private int Cut => Outcome == "failed" ? 400 : Limit;
    }

    /// <summary>
    /// The kinds that are notifications, not asks: something happened and nothing waits on the person. They are listed in
    /// the bell, counted in "notifications" and never in needsYou. A later informational kind is one more entry here.
    /// </summary>
    internal static readonly IReadOnlyList<string> InfoKinds = [PackageKind];

    /// <summary>Whether this alert kind is a notification that needs no answer.</summary>
    internal static bool IsInfo(string kind) => InfoKinds.Contains(kind);

    /// <summary>Every kind app.overview's alerts can carry: each needs a why and a what-resolves-it in <see cref="Concierge.NeedsYouGuide"/>.</summary>
    internal static readonly IReadOnlyList<string> AlertKinds = ["question", "program", "approval", "host", "tool", "folder", "release", "sync",
        NeedsYouRules.StalledKind, NeedsYouRules.BlockedKind, LeftOutKind, ApprovalListKind, "action", PackageKind,Ops.KernelMemoryWatchdog.WarnKind, Ops.KernelMemoryWatchdog.HoldKind];

    /// <summary>The kinds a dismissal hides here: the person's choice for the others (requests an agent waits on) is not this call's.</summary>
    private static readonly HashSet<string> HiddenWhenDismissed = ["stalled", "sync", "kernelMemoryWarn", "kernelMemoryHold",
        "approval", "program", "host", "tool", "folder", "action", "release", LeftOutKind];

    /// <summary>The approvals, network, tool and folder requests waiting for the person, each with its time, kind, short title and team.</summary>
    private void NewestAsks(List<NeedsYouItem> into, IReadOnlyList<TeamSummary> teams)
    {
        string? TeamName(long id) => teams.FirstOrDefault(t => t.Id == id)?.Name;
        // The id names the ask (its row number); the fingerprint is its time, so a new ask of the same id shows again.
        void Add(string at, string kind, string title, string? team, string id = "", string? fingerprint = null)
        {
            if (DateTimeOffset.TryParse(at, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var when)) into.Add(new(when, kind, title, team, id, fingerprint ?? at));
        }
        string Id(long n) => n.ToString(System.Globalization.CultureInfo.InvariantCulture);
        try
        {
            // A program an agent asks to run on this computer is its own kind, named by its command line.
            foreach (var a in bus.Integrations?.HostTasks?.Service.Store.PendingAsks() ?? [])
                Add(a.At, "program", Tasks.HostTaskRpc.AskTitle(a), TeamName(a.TeamId), Id(a.Id));
            foreach (var a in (bus.Integrations?.Asks(null, pendingOnly: true) ?? []).Where(a => !a.Integration.StartsWith("task:", StringComparison.Ordinal)))
                Add(a.At, "approval", $"{a.Integration} {a.Action ?? (a.Args.Count > 0 ? a.Args[0] : "")}".Trim(), TeamName(a.TeamId), Id(a.Id));
            foreach (var a in bus.NetworkAsks?.Asks() ?? []) Add(a.At, "host", a.Host, a.Team, Id(a.Id));
            foreach (var a in bus.ToolAsks?.Asks() ?? []) Add(a.At, "tool", a.Tool, a.Team, Id(a.Id));
            foreach (var a in bus.FolderAsks?.Asks() ?? []) Add(a.At, "folder", a.Path, a.Team, Id(a.Id));
            // A release checklist's id is its team and platform; its fingerprint changes with the lines still failing.
            foreach (var c in bus.ReleaseChecklist?.Entries() ?? [])
                Add(c.At, "release", $"{c.Platform} release setup: {c.Lines.Count(l => l.State == Tasks.ReleaseCheckLine.Fail)} to fix", c.Team,
                    $"{c.TeamId}/{c.Platform}", c.State + "|" + string.Join("|", c.Lines.Where(l => l.State == Tasks.ReleaseCheckLine.Fail).Select(l => l.Text)));
        }
        catch (Microsoft.Data.Sqlite.SqliteException) { /* the counts stand; the notification just names nothing */ }
    }
}
