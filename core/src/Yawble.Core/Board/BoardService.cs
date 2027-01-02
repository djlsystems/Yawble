using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Teams;

namespace Yawble.Core.Board;

/// <summary>
/// THE BOARD (a Kanban and the backlog): every team's cards in four lanes, and the person's backlog.
/// <list type="bullet">
/// <item>Cards follow the bus (<see cref="BoardProjector"/>, read every second from where it left off).</item>
/// <item>The person moves, edits or comments on a card: each is written on the card's trail and told to the team's
///   Manager, which is woken by it; the card is marked "awaiting manager" until the Manager next says anything.</item>
/// <item>The backlog: items are pending until the person marks them ready; a ready item is dispatched to a team's
///   Manager as a spec, which it cuts into cards (<c>board plan</c>) and gives to members (<c>tell</c> with <c>card</c>).
///   When that deliverable is declared complete the item is "declared"; only the person marks it implemented.</item>
/// </list>
/// </summary>
public sealed partial class BoardService(BoardStore store, BusEngine bus, Action<string>? log = null)
{
    /// <summary>A deleted team's cards go with it.</summary>
    public void ForgetTeam(long teamId) => store.DeleteTeam(teamId);

    public const string ChangedEvent = "board.changed";

    /// <summary>
    /// Raised when what the board shows changes outside the bus: the person's clear done or restore, or a cleared card
    /// un-clearing itself by leaving Done (whoever moved it). Open boards refresh.
    /// </summary>
    public Action? Changed
    {
        get => _changed;
        set { _changed = value; store.Uncleared = value; }
    }
    private Action? _changed;
    public static readonly TimeSpan ProjectEvery = TimeSpan.FromSeconds(1);
    private readonly BoardProjector _projector = new(store);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private static readonly IReadOnlySet<string> NoTesters = new HashSet<string>();

    /// <summary>The app's data folder: an item's attached files are kept in its backlog/&lt;label&gt;/. Null: items take no files.</summary>
    public string? DataDir { get; init; }

    /// <summary>
    /// A team's documents folder, where a dispatch puts the item's files (attachments/&lt;label&gt;/); null when there is none.
    /// By default the bus's team repositories say.
    /// </summary>
    public Func<string, string?>? DocumentsOf { get; init; }

    private string? Documents(string team) =>
        DocumentsOf is { } of ? of(team) : bus.Repos is { } repos ? new Teams.TeamDocuments(repos).Root(team) : null;

    public static bool Handles(string method) =>
        method.StartsWith("board.", StringComparison.Ordinal) || method.StartsWith("backlog.", StringComparison.Ordinal) || method == "timeline.get";

    /// <summary>The cards' and deliverables' times (the bus asks it for its deliverable items).</summary>
    public BoardTimeline Timeline { get; } = new(store);

    /// <summary>The board's store (the Deliverables page reads cards, items and times of many deliverables at once).</summary>
    public BoardStore Store => store;

    /// <summary>Reads the bus into the cards until stopped.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(ProjectEvery);
        try
        {
            do
            {
                try { await ProjectAsync(ct); }
                catch (Exception e) when (e is not OperationCanceledException) { log?.Invoke($"board: {e.Message}"); }
            }
            while (await timer.WaitForNextTickAsync(ct));
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Applies every message not read yet, but those an import brought in. Returns how many were read.</summary>
    public async Task<int> ProjectAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var read = 0;
            while (true)
            {
                var after = Math.Max(0, store.Cursor());
                var page = await bus.MessagesFromAsync(after, 500, ct);
                if (page.Count == 0) return read;
                // Read after the page: an import commits its messages and their range together.
                var imported = store.Imported();
                var members = await bus.AllMemberRowsAsync(ct);
                var testers = TesterRule.ByTeam(members);
                _projector.TestersOf = team => testers.TryGetValue(team, out var s) ? s : NoTesters;
                var managers = ManagersByTeam(members);
                _projector.ManagerOf = team => managers.TryGetValue(team, out var name) ? name : null;
                // A tester's hand-back is read over its deliverable's thread, as the completion check reads it.
                var threads = new Dictionary<long, IReadOnlyList<Message>>();
                foreach (var m in page)
                    if (m.Type == MessageTypes.Handback && !threads.ContainsKey(m.CorrelationId) && m.Source.IndexOf('/') is > 0 and var slash
                        && testers.TryGetValue(m.Source[..slash], out var teamTesters) && teamTesters.Contains(m.Source[(slash + 1)..]))
                        threads[m.CorrelationId] = await bus.DeliverableThreadAsync(m.CorrelationId, ct);
                _projector.ThreadOf = d => threads.TryGetValue(d, out var t) ? t : null;
                // One transaction per page: one disk flush for the page, and the cursor moves with what it read.
                var raisedBefore = _projector.LeftOutRaised;
                store.InBatch(() =>
                {
                    foreach (var m in page)
                        if (!imported.Any(r => m.Seq >= r.First && m.Seq <= r.Last)) ApplyOrSkip(m);
                    store.SetCursor(page[^1].Seq);
                });
                read += page.Count;
                TellIfLeftOutChanged(_projector.LeftOutRaised != raisedBefore);
                if (_projector.Swept.Count != 0)
                {
                    var swept = _projector.Swept.ToList();
                    _projector.Swept.Clear();
                    await AfterSweepAsync(swept, ct);
                }
            }
        }
        finally { _gate.Release(); }
    }

    /// <summary>Each team's Manager by name (its member whose role is manager), by team name (any case).</summary>
    public static Dictionary<string, string> ManagersByTeam(IEnumerable<MemberRow> members)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in members)
            if (string.Equals(m.Role, "manager", StringComparison.OrdinalIgnoreCase)) map.TryAdd(m.Team, m.Name);
        return map;
    }

    /// <summary>
    /// Called after a page of messages, a move or an edit that raised a card in Needs you as left out of Done, changed a
    /// raised one or settled it (moved to Done, told again) (<see cref="LeftOutCards"/>): the core tells the screens that
    /// Needs you changed.
    /// </summary>
    public Action? LeftOutChanged { get; set; }

    /// <summary>The cards raised as left out of Done and still standing (the Needs you entries), oldest first.</summary>
    public IReadOnlyList<LeftOutEntry> LeftOutEntries() => LeftOutCards.Entries(store);

    /// <summary>
    /// Why a card is out of Done (<see cref="LeftOutCards.Why"/>), with each team's testers as they are now. A screen's
    /// read: it does not wait for the bus.
    /// </summary>
    public async Task<Func<CardRow, string>> LeftOutWhyAsync(CancellationToken ct = default)
    {
        var testers = TesterRule.ByTeam(await bus.AllMemberRowsForScreenAsync(ct));
        return card => LeftOutCards.Why(card, store.Trail(card.Id), testers.TryGetValue(card.Team, out var s) ? s : NoTesters);
    }

    /// <summary>The standing raised cards as the screens were last told them; null when they could not be read yet.</summary>
    private string? _leftOutStanding = StandingAtStart(store);

    private static string Standing(BoardStore store) =>
        string.Join(",", LeftOutCards.Entries(store).SelectMany(e => e.Cards).OrderBy(c => c.Id).Select(c => $"{c.Id}:{c.Lane}:{c.Status}"));

    private static string? StandingAtStart(BoardStore store)
    {
        try { return Standing(store); }
        catch (Microsoft.Data.Sqlite.SqliteException) { return null; }
    }

    private void TellIfLeftOutChanged(bool raised)
    {
        try
        {
            var standing = Standing(store);
            var changed = raised || (_leftOutStanding is not null && standing != _leftOutStanding);
            _leftOutStanding = standing;
            if (changed) LeftOutChanged?.Invoke();
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log?.Invoke($"board: telling the screens of a card left out of Done failed: {e.Message}");
        }
    }

    /// <summary>The messages skipped so far (each is reported once, also when its page is read again).</summary>
    private readonly HashSet<long> _skipped = [];

    /// <summary>
    /// Applies one message as a unit of the page. A message the projector cannot apply (a payload of a shape it does
    /// not expect, a row a constraint refuses) is skipped: what it had written so far is undone, a warning names its
    /// seq, and the page goes on, so the cursor passes it and the messages after it still reach the board. A failure
    /// of the database itself (busy, disk) is not the message's: it ends the page, which is read again.
    /// </summary>
    private void ApplyOrSkip(Message m)
    {
        try
        {
            store.InUnit("message", () => _projector.Apply(m));
        }
        catch (Exception e) when (IsOfTheMessage(e))
        {
            if (!_skipped.Add(m.Seq)) return;
            Logs.Diag.Warning("board", $"message {m.Seq} ({m.Type}) could not be applied to the board and was skipped: {e.GetType().Name}: {e.Message}",
                ("seq", m.Seq), ("type", m.Type), ("source", m.Source), ("deliverable", m.CorrelationId), ("exception", e.GetType().Name));
        }
    }

    // SQLite result codes that speak of the row, not of the database: TOOBIG, CONSTRAINT, MISMATCH, RANGE.
    private static bool IsOfTheMessage(Exception e) =>
        e is Microsoft.Data.Sqlite.SqliteException sql ? sql.SqliteErrorCode is 18 or 19 or 20 or 25 : e is not OperationCanceledException;

    /// <summary>How a missing argument of these methods reads.</summary>
    private static readonly ArgErrors Missing = new(Required: "missing '{0}'", Number: "missing '{0}'");

    public Task<JsonNode?> DispatchAsync(string method, JsonObject? p, CancellationToken ct) => HandleAsync(method, new RpcArgs(p, Missing), ct);

    private async Task<JsonNode?> HandleAsync(string method, RpcArgs p, CancellationToken ct)
    {
        await ProjectAsync(ct); // what the person sees includes everything said so far
        return method switch
        {
            "board.list" => await ListAsync(p, ct),
            "board.clearDone" => ClearDone(p),
            "board.restore" => Restore(CardNo(p, "id")),
            "board.card" => await CardAsync(CardNo(p, "id"), ct),
            "board.move" => await MoveAsync(CardNo(p, "id"), p.Str("lane"), p.OptText("note", trim: false), ct),
            "board.edit" => await EditAsync(CardNo(p, "id"), p.OptText("title", trim: false), p.OptText("status", trim: false), p.OptText("note", trim: false), ct),
            "board.comment" => await CommentAsync(CardNo(p, "id"), p.Str("text"), ct),
            "timeline.get" => await TimelineAsync(p["card"] is JsonValue cv && cv.TryGetValue<string>(out _) ? CardNo(p, "card") : p.OptLong("card"), p.OptLong("deliverable"), ct),

            "backlog.list" => Items(store.Items(p.Flag("archived"))),
            "backlog.add" => AddItem(p),
            "backlog.edit" => EditItem(p.Long("id"), p.OptText("title", trim: false), EditedText(p, "body"), p.OptText("state", trim: false), EditedText(p, "team"),
                p["type"] is null ? null : ItemType(p["type"])),
            "backlog.move" => MoveItem(p.Long("id"), p.Str("direction")),
            "backlog.archive" => await ArchiveItemAsync(p.Long("id"), ct),
            "backlog.restore" => ItemJson(Save(ItemOr(p.Long("id")) with { ArchivedAt = null })),
            "backlog.delete" => new JsonObject { ["deleted"] = DeleteItem(p.Long("id")) },
            "backlog.attach" => Attach(p.Long("id"), p.OptText("name", trim: false), p.OptText("base64", trim: false)),
            "backlog.detach" => Detach(p.Long("id"), p.Str("name")),
            "backlog.attachment" => Attachment(p.Long("id"), p.Str("name")),
            "backlog.dispatch" => await DispatchItemAsync(p.Long("id"), p.Long("teamId"), p.Flag("again"), ct),
            "backlog.item" => await ItemDetailAsync(p.Long("id"), ct),
            "backlog.position" => PlaceItem(p.Long("id"), p.OptLong("after"), p.OptLong("before")),
            "backlog.dispatchNew" => await DispatchNewAsync(p.Long("id"), Required(p.OptText("name", trim: false), "the new team's name"), p.OptText("managerCli", trim: false),
                p.OptText("repoPath", trim: false), p.OptText("repoUrl", trim: false), ct),
            _ => throw new RpcException("method_not_found", $"unknown method '{method}'"),
        };
    }

    /// <summary>The card a call names in <paramref name="key"/>: its identifier (ENG-3, "card 3"), or the whole number the window still sends.</summary>
    private static long CardNo(RpcArgs p, string key) =>
        p[key] is JsonValue v && v.TryGetValue<string>(out var text) && Ident.Read(text) is { Kind: null or IdentKind.Card } read ? read.Number : p.Long(key);

    /// <summary>The audit method of one card closed by a sweep (deliverable ended or backlog item archived).</summary>
    public const string SweepAuditMethod = "board.sweepClosed";

    /// <summary>
    /// Archives an item: its cards still in Needs You (Blocked) go to Done with the trail note "closed: backlog item
    /// archived", as a deliverable's end closes its own (<see cref="AfterSweepAsync"/>). Archiving again changes nothing.
    /// </summary>
    private async Task<JsonNode> ArchiveItemAsync(long id, CancellationToken ct)
    {
        var item = ItemOr(id);
        var alreadyArchived = item.ArchivedAt is not null;
        var json = ItemJson(Save(item with { ArchivedAt = store.Now() }));
        if (alreadyArchived) return json;
        var label = BoardStore.Label(id);
        var swept = new List<SweptCard>();
        foreach (var card in store.CardsOfItem(id).Where(c => c.Lane == Lanes.NeedsYou).OrderBy(c => c.Id))
        {
            var note = "closed: backlog item archived" + (card.Status == "needs-decision" ? "; its unanswered question was closed as obsolete" : "");
            store.Save(card with { Status = "done", Lane = Lanes.Done });
            store.AddTrail(card.Id, BoardSource, "item archived", note);
            swept.Add(new SweptCard(card.Id, card.Title, card.Team, card.Member, card.Status, card.Deliverable, $"backlog item {label} archived", note));
        }
        if (swept.Count != 0) await AfterSweepAsync(swept, ct);
        return json;
    }

    private const string BoardSource = BoardProjector.BoardSource;

    /// <summary>
    /// After cards were closed by a sweep: each one's unanswered question is closed as obsolete (as question_close_obsolete
    /// does), one audit line is written per card, the team's Manager gets one summary per deliverable, and the screens (Needs
    /// You, the bell, the board's badges, the team's Waiting on you) are told at once. A failure of one step is logged and
    /// never stops the rest: the cards are closed already.
    /// </summary>
    private async Task AfterSweepAsync(IReadOnlyList<SweptCard> swept, CancellationToken ct)
    {
        var closedQuestions = new Dictionary<long, int>();
        foreach (var card in swept)
        {
            try
            {
                var questions = 0;
                if (card.PriorStatus == "needs-decision" && card.Deliverable is { } d && card.Member is { } member)
                    foreach (var seq in await bus.QuestionsOfAsync(card.Team, member, d, ct))
                    {
                        try { await bus.CloseDecisionObsoleteAsync(card.Team, seq, ct); questions++; }
                        catch (BusRefusal) { } // answered or closed meanwhile
                    }
                closedQuestions[card.Card] = questions;
                bus.Audit?.Record(new Provenance.Actor(Provenance.Actor.Host, null), SweepAuditMethod,
                    new JsonObject { ["team"] = card.Team, ["card"] = card.Card, ["deliverable"] = card.Deliverable },
                    questions == 0 ? card.Note : $"{card.Note} ({questions} question{(questions == 1 ? "" : "s")} closed as obsolete)");
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log?.Invoke($"board: closing card {card.Card}'s question after its sweep failed: {e.Message}");
            }
        }
        foreach (var group in swept.Where(c => c.Deliverable is not null).GroupBy(c => (Team: c.Team.ToLowerInvariant(), Deliverable: c.Deliverable!.Value)))
        {
            try
            {
                var cards = group.ToList();
                var closedAsks = cards.Sum(c => closedQuestions.GetValueOrDefault(c.Card));
                var text = $"{string.Join(", ", cards.Select(c => c.Cause).Distinct())}: closed {cards.Count} card{(cards.Count == 1 ? "" : "s")} waiting on the person " +
                    $"({string.Join("; ", cards.Select(c => $"{c.Card} \"{c.Title}\""))})" +
                    (closedAsks == 0 ? "." : $", and {closedAsks} unanswered question{(closedAsks == 1 ? "" : "s")} as obsolete.");
                await bus.NoteSweepAsync(cards[0].Team, group.Key.Deliverable, text, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log?.Invoke($"board: the summary of a sweep of deliverable {group.Key.Deliverable} was not written: {e.Message}");
            }
        }
        _changed?.Invoke();
        LeftOutChanged?.Invoke();
    }

    /// <summary>
    /// Takes back an item just added (docs.moveToBacklog when the document could not be removed): gone as if never added,
    /// whatever its state. False when there was no such item.
    /// </summary>
    public bool TakeBackItem(long id)
    {
        if (store.Item(id) is not { } item) return false;
        if (item.ArchivedAt is null) store.SaveItem(item with { ArchivedAt = store.Now() }); // DeleteItem removes archived items only
        return DeleteItem(id);
    }

    /// <summary>Deletes an archived item, and its attached files with it.</summary>
    private bool DeleteItem(long id)
    {
        if (!store.DeleteItem(id)) return false;
        try { BacklogFiles.Remove(DataDir, BoardStore.Label(id)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log?.Invoke($"the files of {BoardStore.Label(id)} could not be removed: {e.Message}"); }
        return true;
    }

    // ---------------------------------------------------------------- the board

    /// <summary>
    /// board.list, in three shapes; <c>clearedCount</c> is always how many cards the team filter has cleared ("Clear
    /// done", 0037). Which cards, their order and the caps are decided in SQL (<see cref="BoardStore.ShownCards"/>,
    /// <see cref="BoardStore.ClearedPage"/>); only the cards answered are read.
    /// <list type="bullet">
    /// <item>{ team?, doneLimit? } (the board view's poll): the uncleared cards, Done capped to the newest doneLimit
    ///   (default 200, by updated_at), with <c>doneTotal</c> (uncleared Done cards) and <c>doneMore</c>.</item>
    /// <item>{ team?, cleared: true, limit?, before?, q? }: a page of cleared cards, newest cleared first, as
    ///   { cards, clearedCount, next }; next is the cursor for the following page (null at the end).</item>
    /// <item>{ team?, includeCleared: true } (older callers): every card, cleared ones with their clearedAt.</item>
    /// </list>
    /// </summary>
    private async Task<JsonNode> ListAsync(RpcArgs p, CancellationToken ct)
    {
        var team = p.OptText("team", trim: false);
        if (p.Flag("cleared"))
        {
            var limit = (int)Math.Min(WholeArg(p, "limit", min: 1) ?? BoardStore.DefaultClearedPage, BoardStore.MaxClearedPage);
            const string notCursor = "before must be the next cursor of an earlier board.list page";
            if (p.Object?["before"] is JsonValue bv && !bv.TryGetValue<string>(out _)) throw p.Bad(notCursor);
            var before = p.OptText("before") is { } b ? ClearedCursor.Parse(b) ?? throw p.Bad(notCursor) : null;
            var (page, next) = store.ClearedPage(team, limit, before, p.OptText("q", trim: false)?.Trim());
            var cleared = await DecorateAsync(team, page, ct);
            return new JsonObject
            {
                ["cards"] = cleared.Cards,
                ["clearedCount"] = store.ClearedCount(team),
                ["next"] = next?.ToText(),
            };
        }
        if (p.Flag("includeCleared"))
        {
            var all = await DecorateAsync(team, store.Cards(team), ct);
            return ListJson(all.Cards, all.Teams, team);
        }
        var doneLimit = (int)Math.Min(WholeArg(p, "doneLimit", min: 0) ?? BoardStore.DefaultDoneLimit, int.MaxValue);
        var filter = new DoneFilter(FilterText(p, "doneMember"), FilterText(p, "doneQ"));
        // The Done cards still to be rebuilt from their trail are rebuilt first (the lines they get must lie below the mark), then
        // the total and the mark are read in one statement: a card that reaches Done after it is not one the person counted.
        store.RebuildPendingDone(team, filter);
        var (doneTotal, mark) = store.DoneTotalAndMark(team, filter);
        var shown = await DecorateAsync(team, store.ShownCards(team, doneLimit, filter), ct);
        var json = ListJson(shown.Cards, shown.Teams, team);
        json["doneTotal"] = doneTotal;
        json["doneMore"] = doneTotal > doneLimit;
        json["doneMark"] = mark.ToText();
        json["doneFilter"] = new JsonObject { ["member"] = filter.Member, ["q"] = filter.Q };
        return json;
    }

    /// <summary>A filter text of board.list / board.clearDone: trimmed; absent, null or empty is none; a value that is not text is refused.</summary>
    private static string? FilterText(RpcArgs p, string key)
    {
        if (p.Object?[key] is { } node && !(node is JsonValue v && v.TryGetValue<string>(out _))) throw p.Bad($"{key} must be text");
        return p.OptText(key);
    }

    /// <summary>
    /// An optional whole number argument of at least <paramref name="min"/>: absent or null is unset; text, a fraction or
    /// a number below the floor is refused. Larger than a long can hold reads as long's largest (the callers cap it).
    /// </summary>
    private static long? WholeArg(RpcArgs p, string key, long min)
    {
        if (p.Object?[key] is not JsonValue v) return null;
        if (RpcArgs.WholeNumber(v, out var n)) return n >= min ? n : throw p.Bad($"{key} must be a whole number of at least {min}");
        if (v.TryGetValue<double>(out var d) && d == Math.Floor(d) && d > 0) return long.MaxValue; // too large to be exact
        throw p.Bad($"{key} must be a whole number of at least {min}");
    }

    private JsonObject ListJson(JsonArray cards, IReadOnlyList<TeamSummary> teams, string? team) => new()
    {
        ["lanes"] = new JsonArray(Lanes.All.Select(l => (JsonNode)new JsonObject { ["id"] = l.Id, ["label"] = l.Label }).ToArray()),
        ["cards"] = cards,
        ["teams"] = new JsonArray(teams.Select(t => (JsonNode)new JsonObject { ["id"] = t.Id, ["name"] = t.Name }).ToArray()),
        ["clearedCount"] = store.ClearedCount(team),
    };

    /// <summary>The given cards as the board shows them: each with its time, and its member's state and lease.</summary>
    private async Task<(JsonArray Cards, IReadOnlyList<TeamSummary> Teams)> DecorateAsync(string? team, IReadOnlyList<CardRow> cards, CancellationToken ct)
    {
        // A screen's read (the board is polled while it is open): the teams, cards and questions are read without the bus gate.
        var teams = await bus.TeamsForScreenAsync(ct);
        var running = new Dictionary<string, (string State, string? Attention, string? Lease, string? LeaseWhat, int? LeasePosition, long? DecisionId, string? LastRunFailureClass, string? LastRunReason, bool PolicyRefusedStart)>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in teams.Where(t => team is null || TeamNames.Same(t.Name, team)))
        {
            var agents = await bus.AgentCardsForScreenAsync(t.Id, ct);
            var asking = (await bus.OpenDecisionsForScreenAsync(t.Name, ct)).Select(m => m.Source[(m.Source.IndexOf('/') + 1)..]).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var reports = await bus.LatestReportsAsync(t.Name, ct);
            foreach (var c in agents) running[$"{t.Name}/{c.Member.Name}"] = (c.State, Ui.Routes.MonitorRoutes.Attention(c, asking, reports), c.Lease, c.LeaseWhat, c.LeasePosition, c.DecisionId, c.LastRunFailureClass, c.LastRunReason, bus.PolicyRefusedStart(c.Member.Id) is not null);
        }
        var list = new JsonArray();
        var live = await bus.LiveActivityAsync(ct);
        var now = store.UtcNow();
        // What each card shows beside itself, read for all of them at once (a fixed number of statements, not a few per card).
        var extras = store.ExtrasOf([.. cards.Select(c => c.Id)]);
        if (extras.Rebuilt.Count > 0) cards = [.. cards.Select(c => extras.Rebuilt.Contains(c.Id) ? store.Card(c.Id) ?? c : c)];
        var runs = store.RunsOfDeliverables([.. cards.Select(c => c.Deliverable).OfType<long>().Distinct()]);
        var why = cards.Any(IsLeftOut) ? await LeftOutWhyAsync(ct) : null;
        // Each member's newest open card (not in Done; never cleared). Every list holds all of them for its team filter (a
        // page of cleared cards holds none, and none of its cards can be one), so they are found here, not by a read per card.
        var openOf = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in cards.Where(c => c.Member is not null && c.Lane != Lanes.Done)
                     .OrderByDescending(c => c.UpdatedAt, StringComparer.Ordinal).ThenByDescending(c => c.Id))
            openOf.TryAdd($"{c.Team}/{c.Member}", c.Id);
        foreach (var card in cards)
        {
            var key = $"{card.Team}/{card.Member}";
            var isOpen = card.Member is not null && openOf.TryGetValue(key, out var openId) && openId == card.Id;
            // A member running right now is working on its newest open card, though no message has said so yet. Only a
            // queued card: a "stopped" one stays stopped until new work re-queues it.
            var shown = card;
            if (card.Member is not null && running.TryGetValue(key, out var state) && state.State == "running" && card.Status == "queued" && isOpen)
                shown = card with { Status = "running", Lane = card.Placed ? card.Lane : Lanes.InProgress };
            var node = CardJson(shown, teams, extras, why);
            node["time"] = BoardTimeline.OfCardRead(card, extras.Lines.GetValueOrDefault(card.Id) ?? [], live, now,
                card.Deliverable is { } w ? runs.GetValueOrDefault(w) ?? [] : []).Time.ToJson();
            if (card.Member is not null && running.TryGetValue(key, out var s))
            {
                // The ring reads the last run's class and reason here. Attention stays whatever was computed above.
                node["memberState"] = new JsonObject
                {
                    ["state"] = s.State,
                    ["attention"] = s.Attention,
                    ["decisionId"] = s.DecisionId,
                    ["lastRunFailureClass"] = s.LastRunFailureClass,
                    ["lastRunReason"] = s.LastRunReason,
                    ["policyRefusedStart"] = s.PolicyRefusedStart,
                };
                // The heavy-work lease is the member's, for one run: it shows on the card that member is working on (its
                // newest open card), not on its other cards.
                if (s.Lease is "holding" or "waiting" && isOpen)
                    node["lease"] = new JsonObject { ["state"] = s.Lease, ["what"] = s.LeaseWhat, ["position"] = s.LeasePosition };
            }
            list.Add(node);
        }
        return (list, teams);
    }

    /// <summary>Hides the Done cards the person saw (their ids) from the board; nothing is deleted.</summary>
    private JsonNode ClearDone(RpcArgs p)
    {
        var hasIds = p.Object?["ids"] is not null;
        var hasFilter = p.Object?["filter"] is not null;
        if (hasIds && hasFilter) throw p.Bad("give either 'ids' or 'filter', not both");
        int n;
        if (hasFilter)
        {
            if (p.Object!["filter"] is not JsonObject f) throw p.Bad("'filter' must be an object { team?, member?, q?, upTo }");
            var fp = new RpcArgs(f, Missing);
            var mark = f["upTo"] is JsonValue uv && uv.TryGetValue<string>(out var upTo) && DoneMark.Parse(upTo) is { } m
                ? m : throw p.Bad("filter.upTo must be the doneMark of an earlier board.list");
            n = store.ClearDone(FilterText(fp, "team"), new DoneFilter(FilterText(fp, "member"), FilterText(fp, "q")), mark);
        }
        else n = store.ClearDone(Ids(p, "ids"));
        if (n > 0) Changed?.Invoke();
        return new JsonObject { ["cleared"] = n };
    }

    /// <summary>Shows a cleared card on the board again.</summary>
    private JsonNode Restore(long id)
    {
        CardOr(id);
        var restored = store.Restore(id);
        if (restored) Changed?.Invoke();
        return new JsonObject { ["restored"] = restored };
    }

    private async Task<JsonNode> CardAsync(long id, CancellationToken ct)
    {
        var card = CardOr(id);
        var node = CardJson(card, await bus.TeamsAsync(ct), why: IsLeftOut(card) ? await LeftOutWhyAsync(ct) : null);
        node["time"] = TimeOf(card, await bus.LiveActivityAsync(ct), store.UtcNow(), new());
        node["trail"] = new JsonArray(store.Trail(id).Select(t => (JsonNode)new JsonObject
        {
            ["id"] = t.Id, ["at"] = t.At, ["source"] = t.Source, ["kind"] = t.Kind, ["text"] = t.Text,
        }).ToArray());
        if (card.Item is { } label && BoardStore.ItemId(label) is { } itemId && store.Item(itemId) is { } item)
            node["itemTitle"] = item.Title;
        return node;
    }

    /// <summary>A card's time, with the runs of its deliverable read once per list.</summary>
    private JsonObject TimeOf(CardRow card, IReadOnlyList<LiveRunActivity> live, DateTimeOffset now, Dictionary<long, IReadOnlyList<RunSpan>> runs)
    {
        IReadOnlyList<RunSpan> mine = [];
        if (card.Deliverable is { } w && !runs.TryGetValue(w, out mine!)) runs[w] = mine = store.RunsOf(w);
        return Timeline.OfCard(card, live, now, mine).Time.ToJson();
    }

    /// <summary>
    /// timeline.get { card } | { deliverable }: the time, a row of bands per card (one for a card), the deliverable's summary
    /// row (one category per moment) and the markers.
    /// </summary>
    private async Task<JsonNode> TimelineAsync(long? cardId, long? deliverable, CancellationToken ct)
    {
        var live = await bus.LiveActivityAsync(ct);
        var now = store.UtcNow();
        if (cardId is { } id) return BoardTimeline.Json(Timeline.OfCard(CardOr(id), live, now));
        if (deliverable is not { } w) throw new RpcException("bad_params", "timeline.get needs a card or a deliverable");
        var thread = await bus.DeliverableThreadAsync(w, ct);
        var timeline = Timeline.OfDeliverable(w, thread, live, now) ?? throw new RpcException("no_such_deliverable", $"there is no deliverable {w}");
        return BoardTimeline.Json(timeline);
    }

    private async Task<JsonNode> MoveAsync(long id, string lane, string? note, CancellationToken ct)
    {
        if (!Lanes.IsLane(lane)) throw new RpcException("bad_params", $"no lane '{lane}'");
        var card = CardOr(id);
        if (card.Lane == lane && string.IsNullOrWhiteSpace(note)) throw new RpcException("bad_params", "the card is in that lane already");
        var label = Lanes.All.First(l => l.Id == lane).Label;
        store.Save(card with { Lane = lane, Placed = true, AwaitingManager = true });
        store.AddTrail(id, "you", "moved", $"Moved to {label}{Note(note)}");
        TellIfLeftOutChanged(raised: false); // before the Manager is told: the screens do not wait for that
        await WakeManagerAsync(card, $"The person moved card {id} \"{card.Title}\" to {label}{Note(note)}", ct);
        return await CardAsync(id, ct);
    }

    private async Task<JsonNode> EditAsync(long id, string? title, string? status, string? note, CancellationToken ct)
    {
        var card = CardOr(id);
        var changes = new List<string>();
        var next = card;
        if (title is { } t && t.Trim().Length > 0 && t.Trim() != card.Title) { next = next with { Title = t.Trim() }; changes.Add($"title \"{t.Trim()}\""); }
        if (status is { } s && s != card.Status)
        {
            if (!Lanes.Statuses.Contains(s)) throw new RpcException("bad_params", $"no status '{s}'");
            next = next with { Status = s, Lane = Lanes.Of(s), Placed = false };
            changes.Add($"status {s}");
        }
        // Nothing to change would still wake the Manager (a paid run): refused.
        if (changes.Count == 0) throw new RpcException("bad_params", "nothing to change");
        store.Save(next with { AwaitingManager = true });
        store.AddTrail(id, "you", "edited", $"Edited: {string.Join(", ", changes)}{Note(note)}");
        TellIfLeftOutChanged(raised: false);
        await WakeManagerAsync(card, $"The person edited card {id} \"{card.Title}\": {string.Join(", ", changes)}{Note(note)}", ct);
        return await CardAsync(id, ct);
    }

    private async Task<JsonNode> CommentAsync(long id, string text, CancellationToken ct)
    {
        var card = CardOr(id);
        var said = Required(text, "a comment");
        store.Save(card with { AwaitingManager = true });
        store.AddTrail(id, "you", "comment", said);
        await WakeManagerAsync(card, $"The person commented on card {id} \"{card.Title}\": {said}", ct);
        return await CardAsync(id, ct);
    }

    /// <summary>The edit IS the message: the team's Manager is told, in the card's deliverable when it has one.</summary>
    private async Task WakeManagerAsync(CardRow card, string text, CancellationToken ct)
    {
        var manager = await ManagerOfAsync(card.Team, ct);
        var full = $"{text}\nAct on it: tell the member, acknowledge with board comment, or move the card back. Never drop it silently.";
        await bus.PersonTellAsync(card.Team, manager, full, null, ct, new JsonObject { ["about"] = card.Id });
    }

    private async Task<string> ManagerOfAsync(string team, CancellationToken ct)
    {
        var teams = await bus.TeamsAsync(ct);
        var t = TeamNames.Find(teams, x => x.Name, team)
                ?? throw new RpcException("no_such_team", TeamNames.NotFound(team, teams.Select(x => x.Name)));
        return (await bus.AgentCardsAsync(t.Id, ct)).Select(c => c.Member).FirstOrDefault(m => m.Role == "manager")?.Name ?? "Manager";
    }

    // ---------------------------------------------------------------- the backlog

    /// <summary>
    /// A text field of an edit: null when it is absent or JSON null (the old value stays), otherwise the text exactly as
    /// it came, blank included. Any other type is refused.
    /// </summary>
    private static string? EditedText(RpcArgs p, string key) =>
        p[key] switch
        {
            null => null,
            JsonValue v when v.TryGetValue<string>(out var s) => s,
            _ => throw p.Bad($"{key} must be text"),
        };

    /// <summary>
    /// An item's type as given (text, any letter case, padding trimmed), in its canonical spelling. Missing, JSON null,
    /// not text, blank or unknown is refused with <see cref="BacklogTypes.Refusal"/>.
    /// </summary>
    private static string ItemType(JsonNode? given) =>
        given is JsonValue v && v.TryGetValue<string>(out var s) && BacklogTypes.Canonical(s) is { } type
            ? type
            : throw new RpcException("bad_params", BacklogTypes.Refusal);

    /// <summary>backlog.add { title, type, body?, team? }: a new pending item; title and type are needed.</summary>
    private JsonNode AddItem(RpcArgs p)
    {
        var title = Required(p.Str("title"), "a title");
        var type = ItemType(p["type"]);
        return ItemJson(store.AddItem(title, p.OptText("body", trim: false) ?? "", p.OptText("team", trim: false), type));
    }

    /// <summary>
    /// Title and state: null keeps the old value (a blank title keeps it too). Body and team: null keeps the old value;
    /// blank text empties the body and clears the team. Type: null keeps it; otherwise already checked by <see cref="ItemType"/>.
    /// </summary>
    private JsonNode EditItem(long id, string? title, string? body, string? state, string? team, string? type = null)
    {
        var item = ItemOr(id);
        if (state is not null && state is not ("pending" or "ready" or "implemented"))
            throw new RpcException("bad_params", "an item is pending, ready or implemented (declared is the Manager's)");
        if (state == "implemented" && item.State is "pending") throw new RpcException("bad_params", "mark it ready first");
        return ItemJson(Save(item with
        {
            Title = title?.Trim() is { Length: > 0 } t ? t : item.Title,
            Body = body is null ? item.Body : string.IsNullOrWhiteSpace(body) ? "" : body,
            State = state ?? item.State,
            Type = type ?? item.Type,
            Team = team is null ? item.Team : string.IsNullOrWhiteSpace(team) ? null : team,
        }));
    }

    /// <summary>backlog.attach { id, name, base64 }: a file added to the item (any kind, at most 10 MB, 10 an item).</summary>
    private JsonNode Attach(long id, string? name, string? base64)
    {
        var item = ItemOr(id);
        BacklogFiles.Attach(DataDirOr(), item.Label, name, base64);
        return ItemJson(item);
    }

    /// <summary>backlog.detach { id, name }: one of the item's files removed.</summary>
    private JsonNode Detach(long id, string name)
    {
        var item = ItemOr(id);
        BacklogFiles.Detach(DataDirOr(), item.Label, name);
        return ItemJson(item);
    }

    /// <summary>backlog.attachment { id, name } -> { name, size, base64 }: one of the item's files.</summary>
    private JsonNode Attachment(long id, string name)
    {
        var item = ItemOr(id);
        var (stored, bytes) = BacklogFiles.Read(DataDirOr(), item.Label, name);
        return new JsonObject { ["name"] = stored, ["size"] = (long)bytes.Length, ["base64"] = Convert.ToBase64String(bytes) };
    }

    private string DataDirOr() => DataDir ?? throw new RpcException("unavailable", "attached files need the app's data folder");

    private JsonNode MoveItem(long id, string direction)
    {
        var items = store.Items().ToList();
        var i = items.FindIndex(x => x.Id == id);
        if (i < 0) throw new RpcException("no_such_item", $"there is no live item {BoardStore.Label(id)}");
        var j = direction == "up" ? i - 1 : direction == "down" ? i + 1 : throw new RpcException("bad_params", "direction is up or down");
        if (j < 0 || j >= items.Count) return Items(items);
        var (a, b) = (items[i], items[j]);
        store.SaveItem(a with { Position = b.Position });
        store.SaveItem(b with { Position = a.Position });
        return Items(store.Items());
    }

    private async Task<JsonNode> DispatchItemAsync(long id, long teamId, bool again, CancellationToken ct)
    {
        var item = ItemOr(id);
        if (item.State != "ready") throw new RpcException("not_ready", "only a ready item can be dispatched: read it and mark it ready first");
        if (item.DispatchedDeliverable is { } w && !again && store.CardsOfDeliverable(w).Any(c => c.Lane != Lanes.Done))
            throw new RpcException("in_flight", $"{item.Label} is in flight with {item.DispatchedTeam}; dispatch it again only on purpose (again: true)");
        var teams = await bus.TeamsAsync(ct);
        var team = teams.FirstOrDefault(t => t.Id == teamId) ?? throw new RpcException("no_such_team", $"there is no team {teamId}");
        var manager = await ManagerOfAsync(team.Name, ct);
        var text = $"Backlog item {item.Label} \"{item.Title}\" is dispatched to your team. It is a SPEC, not a task: read it with " +
                   $"`backlog` (action show, item {item.Label}), cut it into a few cards with `board` (action plan, item {item.Label}) - " +
                   "three cards a person can read beat nine that restate the spec's headings - then `tell` each member with the card id. " +
                   "Declare the work complete with deliverable_complete when every card is done.";
        // The item's files go to the team's documents, where every member reads them, and the text names them there.
        if (Documents(team.Name) is { } docs)
        {
            try { text = BacklogFiles.WithFiles(text, BacklogFiles.CopyTo(DataDir, item.Label, docs)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new RpcException("io_error", $"the files of {item.Label} could not be put in the team's documents: {e.Message}");
            }
        }
        var message = await bus.PersonTellAsync(team.Name, manager, text, null, ct, new JsonObject { ["item"] = item.Label });
        store.AddDispatch(item.Id, team.Name, message.CorrelationId, Provenance.Actor.Current?.User);
        // An item meant for no team (or one that is gone) is this team's from now on, so an export or a move of the team carries it.
        var meantFor = TeamNames.Find(teams, t => t.Name, item.Team) is null ? team.Name : item.Team;
        return ItemJson(Save(item with { Team = meantFor, DispatchedTeam = team.Name, DispatchedDeliverable = message.CorrelationId, DispatchedAt = store.Now() }));
    }

    /// <summary>
    /// Makes a team for an item and dispatches it there (Yawble dispatch-to-new): the saved default Manager (Settings >
    /// Teams; on the CLI given, when one is) and the default members ticked "On new teams", working on a folder on this
    /// computer or a repository cloned from its address, like the New team dialog. A picked folder is checked as
    /// teams.create checks it, before the team is made: one that is neither a git repository nor empty is refused
    /// (repo_refused, no team); an empty one becomes a repository, so the team's main repository is recorded at creation.
    /// </summary>
    private async Task<JsonNode> DispatchNewAsync(long id, string name, string? managerCli, string? repoPath, string? repoUrl, CancellationToken ct)
    {
        var item = ItemOr(id);
        if (item.State != "ready") throw new RpcException("not_ready", "only a ready item can be dispatched: read it and mark it ready first");
        var team = name.Trim();
        if ((await bus.TeamsAsync(ct)).Any(t => TeamNames.Same(t.Name, team)))
            throw new RpcException("exists", $"a team named {team} already exists");
        NewTeamPlan plan;
        try { plan = await bus.PlanNewTeamAsync(null, managerCli, null, ct); }
        catch (BusRefusal e) { throw new RpcException(e.Code, e.Message); }
        Teams.NewTeamRepoCheck? folder = null;
        if (repoUrl is null && !string.IsNullOrWhiteSpace(repoPath))
        {
            repoPath = repoPath.Trim();
            folder = (await Teams.NewTeamRepos.CheckAsync([new Teams.NewTeamRepo(null, repoPath)], team, bus.Repos, ct))[0];
            if (!folder.Ok) throw new RpcException("repo_refused", folder.Reason!);
            if (folder.Empty && bus.Repos is null) throw new RpcException("unavailable", "making a repository in an empty folder needs the app's data folder");
        }
        // The team's folder is chosen once, before anything is made: the clone goes by it and the team's row stores it.
        var teamFolder = await bus.PickNewTeamFolderAsync(team, null, ct);
        var made = new List<string>();   // the clone this call made from repoUrl
        if (repoUrl is not null)
        {
            var repos = bus.Repos ?? throw new RpcException("unavailable", "cloning needs the app's data folder");
            try { made.Add(repoPath = await repos.CloneForTeamAsync(team, repoUrl, ct, teamFolder)); }
            catch (ArgumentException e) { throw new RpcException("clone_failed", e.Message); }
        }
        var inited = new List<string>(); // the .git this call made in an empty folder
        long teamId;
        try
        {
            if (folder is not null) await Teams.NewTeamRepos.InitIfEmptyAsync(team, repoPath!, folder, bus.Repos!, inited, ct);
            // A team not made whole is deleted again by CreatePlannedTeamAsync itself.
            teamId = await bus.CreatePlannedTeamAsync(team, plan, repoPath, ct, folder: teamFolder);
        }
        catch (Exception) when (inited.Count > 0 || made.Count > 0)
        {
            // No team: a clone goes, and a picked folder is left as the person picked it (empty), to pick again.
            var left = new List<string>();
            foreach (var path in made.Concat(inited)) Teams.TeamRepos.RemoveMade(path, left);
            throw;
        }
        return await DispatchItemAsync(id, teamId, again: true, ct);
    }

    private JsonNode PlaceItem(long id, long? after, long? before)
    {
        var item = ItemOr(id);
        if (item.ArchivedAt is not null) throw new RpcException("bad_params", "an archived item has no place in the list; restore it first");
        store.PlaceItem(id, after, before);
        return Items(store.Items());
    }

    /// <summary>An item with every dispatch: the team, the deliverable's state and cards, who ran and what it used.</summary>
    private async Task<JsonNode> ItemDetailAsync(long id, CancellationToken ct)
    {
        var item = ItemOr(id);
        var work = store.WorkOfItems([item])[id];
        var node = ItemJson(item, work);
        node["oldNumbers"] = new JsonArray([.. OldNumbersOf(item).Select(n => (JsonNode)new JsonObject
        {
            ["label"] = BoardStore.Label(n.Was), ["id"] = n.Now?.Id, ["now"] = n.Now?.Label, ["title"] = n.Now?.Title, ["self"] = n.Now?.Id == item.Id,
        })]);
        var ends = work.Involved.ToDictionary(d => d.Deliverable, d => d.End);
        // A screen's read (an open item is polled): the teams and their deliverables are read without the bus gate.
        var teams = await bus.TeamsForScreenAsync(ct);
        var deliverables = new Dictionary<string, IReadOnlyList<DeliverableSummary>>(StringComparer.OrdinalIgnoreCase);
        var list = new JsonArray();
        foreach (var d in store.Dispatches(id))
        {
            var team = TeamNames.Find(teams, t => t.Name, d.Team);
            DeliverableSummary? wf = null;
            if (team is not null)
            {
                if (!deliverables.TryGetValue(team.Name, out var known))
                {
                    try { known = await bus.DeliverablesForScreenAsync(team.Name, 200, ct, time: false); }
                    catch (Exception e) when (e is BusRefusal or ArgumentException or InvalidOperationException) { known = []; }
                    deliverables[team.Name] = known;
                }
                wf = known.FirstOrDefault(w => w.Id == d.Deliverable);
            }
            var cards = store.CardsOfDeliverable(d.Deliverable);
            var usage = store.UsageOf(d.Deliverable);
            list.Add(new JsonObject
            {
                ["team"] = d.Team, ["teamId"] = team?.Id, ["teamGone"] = team is null, ["deliverable"] = d.Deliverable,
                ["dispatchedAt"] = d.DispatchedAt, ["dispatchedBy"] = d.DispatchedBy,
                ["endedAt"] = ends.GetValueOrDefault(d.Deliverable)?.At, ["endedHow"] = ends.GetValueOrDefault(d.Deliverable)?.How,
                ["reopened"] = ends.GetValueOrDefault(d.Deliverable)?.Reopened,
                ["state"] = wf?.State, ["ending"] = wf?.Ending, ["busy"] = wf is null ? null : new JsonArray([.. wf.Busy.Select(b => (JsonNode?)JsonValue.Create(b))]),
                ["lastAt"] = wf?.LastAt.ToString("O"),
                ["cards"] = cards.Count, ["cardsDone"] = cards.Count(c => c.Lane == Lanes.Done),
                ["runs"] = usage.Runs, ["members"] = new JsonArray([.. usage.Members.Select(m => (JsonNode?)JsonValue.Create(m))]),
                ["inputTokens"] = usage.InputTokens, ["outputTokens"] = usage.OutputTokens,
                ["firstStart"] = usage.FirstStart, ["lastEnd"] = usage.LastEnd,
            });
        }
        node["dispatches"] = list;
        // Work of the item under deliverables it was not dispatched as (its cards carry the item).
        node["otherDeliverables"] = new JsonArray([.. work.Involved.Where(d => !d.Dispatched).Select(d => (JsonNode)new JsonObject
        {
            ["team"] = d.Team, ["deliverable"] = d.Deliverable, ["cards"] = d.Cards,
            ["endedAt"] = d.End?.At, ["endedHow"] = d.End?.How, ["reopened"] = d.End?.Reopened,
        })]);
        return node;
    }

    // ---------------------------------------------------------------- the Manager's tools

    /// <summary>The Manager's <c>board</c> tool: show, plan, move, comment.</summary>
    public async Task<string> BoardToolAsync(RunContext run, JsonObject args, CancellationToken ct)
    {
        await ProjectAsync(ct);
        RpcArgs a = args;
        var team = run.Member.Team;
        var keys = run.Engine.KeysOfTeam(run.Member.TeamId);
        string C(long n) => Ident.Show(keys, IdentKind.Card, n);
        var action = a.OptText("action", trim: false) ?? "show";
        switch (action)
        {
            case "show" when args["card"] is not null:
            {
                // One card in full: what a member reads before working it ("as described on the card").
                var card = TeamCard(args, team, run.Engine.KeysOfTeam(run.Member.TeamId));
                var sb = new StringBuilder();
                sb.AppendLine($"card {C(card.Id)}: {card.Title}");
                sb.AppendLine($"lane {card.Lane}, {card.Status}, {(card.Member ?? "unassigned")}{(card.Item is null ? "" : $", backlog {card.Item}")}");
                if (RetriedIn(card.Id, keys) is { } retried) sb.AppendLine($"{retried} (a host the person allowed after it was blocked)");
                sb.AppendLine();
                if (store.Hosts(card.Id) is { Count: > 0 } named) sb.AppendLine($"hosts: {string.Join(", ", named)}");
                sb.AppendLine(string.IsNullOrWhiteSpace(card.Body) ? "(no description: the instruction you were given is the card)" : card.Body.Trim());
                var trail = store.Trail(card.Id);
                if (trail.Count > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine("Trail:");
                    foreach (var t in trail.TakeLast(20)) sb.AppendLine($"  {t.At[..Math.Min(16, t.At.Length)]} {t.Source} {t.Kind}: {t.Text}");
                }
                return sb.ToString().TrimEnd();
            }
            case "show":
            {
                var sb = new StringBuilder();
                foreach (var (laneId, label) in Lanes.All)
                {
                    var cards = store.Cards(team).Where(c => c.Lane == laneId).ToList();
                    sb.AppendLine($"{label} ({cards.Count})");
                    foreach (var c in cards)
                        sb.AppendLine($"  card {C(c.Id)}: {c.Title} [{c.Status}] {(c.Member ?? "unassigned")}{(c.Item is null ? "" : $" {c.Item}")}{(c.AwaitingManager ? " (awaiting you)" : "")}" +
                                      (RetriedIn(c.Id, keys) is { } retried ? $" ({retried})" : ""));
                }
                return sb.ToString().TrimEnd();
            }
            case "plan":
            {
                if (run.Member.Role != MemberRole.Manager) throw new BusRefusal("not_allowed", "only the Manager plans cards");
                var title = Required(a.OptText("title", trim: false), "a title");
                var hosts = CardHostsArg(args); // checked before the card is made: a bad host plans nothing
                var itemLabel = a.OptText("item", trim: false) is { } l && BoardStore.ItemId(l) is { } iid ? BoardStore.Label(iid) : null;
                var card = store.AddCard(team, null, itemLabel, title, a.OptText("body", trim: false) ?? "", "queued", Lanes.Todo, run.Deliverable == 0 ? null : run.Deliverable);
                store.AddTrail(card.Id, run.Member.Name, "planned", title);
                if (hosts is { Count: > 0 })
                {
                    store.SetHosts(card.Id, hosts);
                    store.AddTrail(card.Id, run.Member.Name, "hosts", $"Hosts: {string.Join(", ", hosts)}");
                }
                // Another deliverable owns this item: planning its cards here splits the item's work from its own deliverable.
                var elsewhere = itemLabel is not null && BoardStore.ItemId(itemLabel) is { } owned && store.Item(owned) is { DispatchedDeliverable: { } own } owner
                    && run.Deliverable != 0 && own != run.Deliverable
                    ? $" Warning: {owner.Label} is deliverable {own}'s item, and you are planning it under deliverable {run.Deliverable}. Prefer doing its cards in deliverable {own}; " +
                      $"if they are done here, {owner.Label}'s own deliverable is completed with this one, citing where the work landed." : "";
                var unlisted = run.Deliverable != 0 && !await bus.HasPersonNeedsAsync(run.Member.TeamId, run.Deliverable, ct)
                    ? " Say early what this deliverable will need from the person, with person_needs." : "";
                return $"ok: planned card {C(card.Id)} \"{card.Title}\" in To Do, unassigned. Give it to a member with tell (member, instruction, card: {C(card.Id)})." + elsewhere + unlisted +
                       (hosts is { Count: > 0 } ? $" Its hosts ({string.Join(", ", hosts)}) not already allowed are asked in one Needs you entry when you tell the member." : "");
            }
            case "move":
            {
                var card = TeamCard(args, team, run.Engine.KeysOfTeam(run.Member.TeamId));
                var lane = a.OptText("lane", trim: false) ?? throw new BusRefusal("bad_params", "move needs a lane: todo, in-progress, blocked or done");
                if (!Lanes.IsLane(lane)) throw new BusRefusal("bad_params", "lane is todo, in-progress, blocked or done");
                var note = a.OptText("note", trim: false);
                // Anyone but the tester itself (the Manager, a developer) closing a tester's card the
                // tester has not tested says why, on the card.
                var untested = lane == Lanes.Done && card.Lane != Lanes.Done
                    ? await UntestedTesterAsync(run.Member.TeamId, card, ct) : null;
                if (untested is not null && string.Equals(untested, run.Member.Name, StringComparison.OrdinalIgnoreCase)) untested = null;
                if (untested is not null && string.IsNullOrWhiteSpace(note))
                    throw new BusRefusal("needs_reason",
                        $"card {C(card.Id)} is {untested}'s and {untested} has not run on it yet. Give it to {untested} with tell (card: {C(card.Id)}), " +
                        "or move it to done with the reason in note (for example \"no tester on this team\" or \"the person asked to skip testing\").");
                store.Save(card with { Lane = lane, Placed = true });
                store.AddTrail(card.Id, run.Member.Name, "moved", $"Moved to {Lanes.All.First(x => x.Id == lane).Label}{Note(note)}");
                if (untested is not null) store.AddTrail(card.Id, run.Member.Name, "comment", $"Done without {untested}'s test: {note!.Trim()}");
                TellIfLeftOutChanged(raised: false);
                return $"ok: card {C(card.Id)} is in {lane}.";
            }
            case "comment":
            {
                var card = TeamCard(args, team, run.Engine.KeysOfTeam(run.Member.TeamId));
                store.AddTrail(card.Id, run.Member.Name, "comment", Required(a.OptText("text", trim: false), "text"));
                return $"ok: commented on card {C(card.Id)}.";
            }
            case "edit":
            {
                if (run.Member.Role != MemberRole.Manager) throw new BusRefusal("not_allowed", "only the Manager edits cards");
                var card = TeamCard(args, team, run.Engine.KeysOfTeam(run.Member.TeamId));
                var title = a.OptText("title", trim: false);
                var body = a.OptText("body", trim: false);
                var hosts = CardHostsArg(args);
                if (title is null && body is null && hosts is null) throw new BusRefusal("bad_params", "edit needs a new title, a new body, hosts, or more than one");
                if (title is not null || body is not null)
                {
                    store.Save(card with { Title = title ?? card.Title, Body = body ?? card.Body });
                    store.AddTrail(card.Id, run.Member.Name, "edited", title is not null ? $"Retitled: {title}" : "Rescoped the card");
                }
                if (hosts is not null)
                {
                    store.SetHosts(card.Id, hosts);
                    store.AddTrail(card.Id, run.Member.Name, "hosts", hosts.Count == 0 ? "Hosts cleared" : $"Hosts: {string.Join(", ", hosts)}");
                }
                return $"ok: card {C(card.Id)} edited.";
            }
            default:
                throw new BusRefusal("bad_params", "action is show, plan, edit, move or comment");
        }
    }

    /// <summary>
    /// The Manager's <c>backlog</c> tool: show an item dispatched to its team, list its team's items, or add an item
    /// item for the person to review (it starts pending: the person marks it ready and dispatches it).
    /// </summary>
    public string BacklogTool(RunContext run, JsonObject args)
    {
        RpcArgs a = args;
        var action = a.OptText("action", trim: false) ?? (a.OptText("item", trim: false) is null ? "list" : "show");
        if (action == "list")
        {
            var mine = store.Items().Where(i => string.Equals(i.Team, run.Member.Team, StringComparison.OrdinalIgnoreCase)
                || string.Equals(i.DispatchedTeam, run.Member.Team, StringComparison.OrdinalIgnoreCase)).ToList();
            return mine.Count == 0 ? "No backlog items for your team."
                : string.Join(Environment.NewLine, mine.Select(i => $"{i.Label} [{i.State}] [{i.Type}] {i.Title}"));
        }
        if (action == "add")
        {
            if (run.Member.Role != MemberRole.Manager) throw new BusRefusal("not_allowed", "only the Manager adds backlog items");
            var title = Required(a.OptText("title", trim: false), "a title");
            var type = args["type"] is JsonValue tv && tv.TryGetValue<string>(out var given) ? BacklogTypes.Canonical(given) : null;
            if (type is null) throw new BusRefusal("bad_params", BacklogTypes.Refusal);
            var added = store.AddItem(title, a.OptText("body", trim: false) ?? "", run.Member.Team, type);
            return $"ok: added {added.Label} [{added.Type}] \"{added.Title}\" for the person to review (pending). It is not work until the person decides.";
        }
        if (action is not ("show" or "was")) throw new BusRefusal("bad_params", "action is list, show, was or add");
        var id = BoardStore.ItemId(a.OptText("item", trim: false)) ?? throw new BusRefusal("bad_params", $"backlog {action} needs item, e.g. B007");
        if (action == "was") return WasAnswer(run, id);
        var item = store.Item(id);
        var hint = AlsoAnOldNumber(run, id);
        if (item is null || !string.Equals(item.DispatchedTeam, run.Member.Team, StringComparison.OrdinalIgnoreCase))
            throw new BusRefusal("not_found", $"{BoardStore.Label(id)} was not dispatched to your team" + (hint is null ? "" : $". {hint}"));
        var shown = (hint is null ? "" : $"Note: {hint}\n\n") + $"{item.Label} [{item.State}] [{item.Type}]: {item.Title}\n\n{item.Body}";
        if (Documents(run.Member.Team) is { } docs) shown = BacklogFiles.WithFiles(shown, FilesInDocuments(run, item, docs));
        var notes = OldNumbersOf(item, run.Member.TeamId).Select(n => OldNumberNote(run, item, n.Was, n.Now)).ToList();
        return notes.Count == 0 ? shown : $"{shown.TrimEnd()}\n\n{string.Join("\n", notes)}";
    }

    /// <summary>
    /// The item's files in the team's documents. An imported item not sent from this computer since (no dispatch history is
    /// carried) has them, if at all, under an old number.
    /// </summary>
    private IReadOnlyList<string> FilesInDocuments(RunContext run, ItemRow item, string documents)
    {
        var earlier = store.WasOfItems([item.Id])[item.Id].Select(w => BoardStore.Label(w.Number)).Distinct().ToList();
        return earlier.Count == 0 || store.Dispatches(item.Id).Any(d => string.Equals(d.Team, run.Member.Team, StringComparison.OrdinalIgnoreCase))
            ? BacklogFiles.InDocuments(DataDir, item.Label, documents)
            : BacklogFiles.OwnInDocuments(DataDir, item.Label, earlier, documents);
    }

    // An old number is followed only through the rows of the caller's team's imports, and an item moved to another team
    // since is named by its number alone, never its title.
    private static bool IsCallers(RunContext run, ItemRow item) =>
        string.Equals(item.Team, run.Member.Team, StringComparison.OrdinalIgnoreCase)
        || string.Equals(item.DispatchedTeam, run.Member.Team, StringComparison.OrdinalIgnoreCase);

    private static string NowNamed(RunContext run, ItemRow? now) =>
        now is null ? "an item that has since been deleted"
        : IsCallers(run, now) ? $"{now.Label} {now.Title}"
        : $"{now.Label}, which is not your team's item";

    private static string OldNumberNote(RunContext run, ItemRow item, long was, ItemRow? now)
    {
        var start = $"{BoardStore.Label(was)} in this text, from before the import,";
        if (now is null) return $"{start} was {NowNamed(run, now)}";
        return now.Id == item.Id ? $"{start} is this item ({item.Label})" : $"{start} is now {NowNamed(run, now)}";
    }

    /// <summary>The items of the caller's team's imports that had this number, as a tool names them; one whose item has that number still is left out.</summary>
    private IReadOnlyList<string> ItemsOnceNumbered(RunContext run, long number)
    {
        var ids = store.ItemsThatWere(number, run.Member.TeamId).Where(i => i != number).ToList();
        var items = store.ItemsById([.. ids.OfType<long>()]);
        return [.. ids.Select(i => NowNamed(run, i is { } id ? items.GetValueOrDefault(id) : null)).Distinct()];
    }

    /// <summary>What to say beside an answer for a number that also stands, in imported texts, for another item; null when it does not.</summary>
    private string? AlsoAnOldNumber(RunContext run, long number) =>
        ItemsOnceNumbered(run, number) is { Count: > 0 } had
            ? $"{BoardStore.Label(number)} is also an old number from before an import: in imported texts it means {string.Join(" or ", had)}."
            : null;

    /// <summary>backlog was: the items of the caller's team that had this number before an import.</summary>
    private string WasAnswer(RunContext run, long number)
    {
        var label = BoardStore.Label(number);
        var ids = store.ItemsThatWere(number, run.Member.TeamId);
        if (ids.Count == 0) return $"No item of your team had the number {label} before an import.";
        var items = store.ItemsById([.. ids.OfType<long>()]);
        var found = ids.Select(i => i is { } id ? items.GetValueOrDefault(id) : null);
        return string.Join("\n", found.Select(now => $"{label}, before the import, {(now is null ? "was" : "is now")} {NowNamed(run, now)}").Distinct());
    }

    /// <summary>
    /// The tester the card is for, when that tester has not tested it since its latest assignment; null otherwise
    /// (<see cref="TesterRule"/> says who is a tester and what counts as having tested).
    /// </summary>
    private async Task<string?> UntestedTesterAsync(long teamId, CardRow card, CancellationToken ct)
    {
        var testers = (await bus.AllMemberRowsAsync(ct))
            .Where(m => m.TeamId == teamId && TesterRule.IsTester(m))
            .Select(m => m.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return TesterRule.UntestedTester(card, store.Trail(card.Id), testers);
    }

    /// <summary>
    /// board plan / edit's hosts (a list, or one text listing several): null when not given; [] clears. Each host is
    /// read as request_host reads it (<see cref="Integrations.NetworkAskFilter.ParseHosts"/>); any host that may not be
    /// asked about refuses the whole call with its reason, so nothing is written.
    /// </summary>
    private static IReadOnlyList<string>? CardHostsArg(JsonObject args)
    {
        if (args["hosts"] is not { } node) return null;
        List<string?> given = node switch
        {
            JsonArray arr => [.. arr.Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : throw new BusRefusal("bad_params", "hosts is a list of host names, e.g. [\"api.nuget.org\"]"))],
            JsonValue v when v.TryGetValue<string>(out var s) => [s],
            _ => throw new BusRefusal("bad_params", "hosts is a list of host names, e.g. [\"api.nuget.org\"]"),
        };
        if (given.All(string.IsNullOrWhiteSpace)) return [];
        Integrations.NetworkAskFilter.HostList list;
        try { list = Integrations.NetworkAskFilter.ParseHosts(given); }
        catch (ArgumentException e) { throw new BusRefusal("bad_params", e.Message); }
        if (list.Refused.Count > 0)
            throw new BusRefusal("bad_params", "hosts: " + string.Join("; ", list.Refused.Select(r => $"'{r.Given}': {r.Problem}")) + ". Nothing was written.");
        return list.Hosts;
    }

    /// <summary>
    /// The card's title and the hosts named on it (board plan/edit hosts), when the card is the team's; null otherwise or
    /// with no hosts. The Manager's tell with the card asks them for the member (Gateway/McpBusServer.cs).
    /// </summary>
    public (string Title, IReadOnlyList<string> Hosts)? CardHosts(string team, long cardId)
    {
        var card = store.Card(cardId);
        if (card is null || !string.Equals(card.Team, team, StringComparison.OrdinalIgnoreCase)) return null;
        var hosts = store.Hosts(cardId);
        return hosts.Count == 0 ? null : (card.Title, hosts);
    }

    /// <summary>The card number a tool gives: a JSON number, or text ("ENG-1713", "1713", "card 1713") of this team's.</summary>
    private static long? CardNumber(JsonNode? value, IReadOnlyCollection<string> teamKeys) =>
        value is JsonValue v ? v.TryGetValue<long>(out var n) ? n : v.TryGetValue<string>(out var s) ? Ident.NumberOf(s, IdentKind.Card, teamKeys) : null : null;

    private CardRow TeamCard(JsonObject args, string team, IReadOnlyCollection<string> teamKeys)
    {
        var id = CardNumber(args["card"], teamKeys) ?? throw new BusRefusal("bad_params", $"which card? (card: {Ident.Expected(IdentKind.Card)})");
        var card = store.Card(id);
        if (card is null || !string.Equals(card.Team, team, StringComparison.OrdinalIgnoreCase)) throw new BusRefusal("not_found", $"your team has no card {id}");
        return card;
    }

    // ---------------------------------------------------------------- JSON and plumbing

    /// <summary>"retried in deliverable 12" / "retried in deliverables 12 and 15" for a card with retries (0079); null for none.</summary>
    private string? RetriedIn(long cardId, IReadOnlyCollection<string>? keys = null)
    {
        var retries = store.Retries(cardId).Select(r => Ident.Show(keys, IdentKind.Deliverable, r.Deliverable)).ToList();
        return retries.Count switch
        {
            0 => null,
            1 => $"retried in deliverable {retries[0]}",
            _ => $"retried in deliverables {string.Join(", ", retries.Take(retries.Count - 1))} and {retries[^1]}",
        };
    }

    /// <summary>A card as the wire has it. <paramref name="extras"/>: its trail count, retries and hosts as read for a whole list; null: read for this card.</summary>
    private JsonObject CardJson(CardRow c, IReadOnlyList<TeamSummary> teams, CardExtras? extras = null, Func<CardRow, string>? why = null) => new()
    {
        ["id"] = c.Id, ["team"] = c.Team, ["teamId"] = teams.FirstOrDefault(t => string.Equals(t.Name, c.Team, StringComparison.OrdinalIgnoreCase))?.Id,
        ["member"] = c.Member, ["item"] = c.Item, ["title"] = c.Title, ["body"] = c.Body, ["status"] = c.Status, ["lane"] = c.Lane,
        ["placed"] = c.Placed, ["awaitingManager"] = c.AwaitingManager, ["deliverable"] = c.Deliverable,
        ["createdAt"] = c.CreatedAt, ["updatedAt"] = c.UpdatedAt,
        ["trailCount"] = extras is null ? store.TrailCount(c.Id) : extras.TrailCounts.GetValueOrDefault(c.Id), ["clearedAt"] = c.ClearedAt,
        ["endedAt"] = c.EndedAt, ["endedHow"] = c.EndedHow,
        // The deliverables that retry this card's blocked work (0079): [{ deliverable, at }], oldest first; none: [].
        ["retries"] = new JsonArray([.. (extras is null ? store.Retries(c.Id) : extras.Retries.GetValueOrDefault(c.Id) ?? [])
            .Select(r => (JsonNode)new JsonObject { ["deliverable"] = r.Deliverable, ["at"] = r.At })]),
        // The hosts the Manager named on the card (0080), asked in one Needs you entry when a member is told it; none: [].
        ["hosts"] = new JsonArray([.. (extras is null ? store.Hosts(c.Id) : extras.Hosts.GetValueOrDefault(c.Id) ?? []).Select(h => (JsonNode)h)]),
        // What a finished card not yet in Done waits on: the Manager's review, or the team's resume first; null otherwise.
        ["waiting"] = Waiting(c, teams, why),
    };

    /// <summary>Whether the card says it was left out of Done when its deliverable ended (<see cref="LeftOut"/>).</summary>
    private static bool IsLeftOut(CardRow c) => LeftOut(c.Lane, c.Deliverable, c.EndedHow) is not null;

    /// <summary>A card's <c>waiting</c> as every card on the wire carries it, with its team's hold read from <paramref name="teams"/>.</summary>
    public static JsonObject? Waiting(CardRow c, IReadOnlyList<TeamSummary> teams, Func<CardRow, string>? why = null)
    {
        if (LeftOut(c.Lane, c.Deliverable, c.EndedHow) is not { } left) return Waiting(c.Status, c.Lane, TeamHeld(teams, c.Team));
        if (why is not null) left["hint"] = $"{why(c)} Move it to Done, or give it back to a member to work it again.";
        return left;
    }

    /// <summary>
    /// A card still out of Done whose deliverable has ended (completed, closed or expired): { kind "left-out", label, hint,
    /// deliverable, how }, so the card says it was left out instead of waiting on a review nobody will run. Null otherwise.
    /// </summary>
    public static JsonObject? LeftOut(string lane, long? deliverable, string? endedHow)
    {
        if (lane == Lanes.Done || deliverable is not { } d || endedHow is not ("completed" or "closed" or "expired")) return null;
        return new JsonObject
        {
            ["kind"] = "left-out",
            ["label"] = $"Left out when deliverable {d} {endedHow}",
            ["hint"] = "Nobody works this card any more. Move it to Done, or give it back to a member to work it again.",
            ["deliverable"] = d,
            ["how"] = endedHow,
        };
    }

    /// <summary>The team takes no new runs (paused or archived), as the team list read for the whole list says.</summary>
    private static bool TeamHeld(IReadOnlyList<TeamSummary> teams, string team) =>
        TeamNames.Find(teams, t => t.Name, team) is { } t && (t.Paused || t.Archived);

    /// <summary>
    /// A card's <c>waiting</c>: { kind, label, hint } when its member finished (status handback or completed) but it is not
    /// in Done, so it waits on the Manager's review (kind "review"), or on the team's resume when the team is paused
    /// ("review-paused"). Null for a Done card and any other status.
    /// </summary>
    public static JsonObject? Waiting(string status, string lane, bool teamPaused)
    {
        if (lane == Lanes.Done) return null;
        var finished = status switch
        {
            "handback" => "Handed back",
            "completed" => "Run finished",
            _ => null,
        };
        if (finished is null) return null;
        const string hint = "A card moves to Done after the Manager reviews the hand-back and a tester passes it.";
        return teamPaused
            ? new JsonObject
            {
                ["kind"] = "review-paused",
                ["label"] = $"{finished}, waiting for the Manager (team paused)",
                ["hint"] = hint + " Resume team to let the Manager run.",
            }
            : new JsonObject
            {
                ["kind"] = "review",
                ["label"] = $"{finished}, waiting for the Manager's review",
                ["hint"] = hint,
            };
    }

    private JsonNode Items(IEnumerable<ItemRow> items)
    {
        var rows = items.ToList();
        var work = store.WorkOfItems(rows);
        var was = store.WasOfItems([.. rows.Select(i => i.Id)]);
        return new JsonArray(rows.Select(i => (JsonNode)ItemJson(i, work[i.Id], was)).ToArray());
    }

    private JsonObject ItemJson(ItemRow i, BoardStore.ItemWork? work = null, ILookup<long, BoardStore.WasNumber>? was = null)
    {
        work ??= store.WorkOfItems([i])[i.Id];
        was ??= store.WasOfItems([i.Id]);
        var inFlight = i.DispatchedDeliverable is { } w && store.CardsOfDeliverable(w).Any(c => c.Lane != Lanes.Done);
        return new JsonObject
        {
            ["id"] = i.Id, ["label"] = i.Label, ["team"] = i.Team, ["title"] = i.Title, ["body"] = i.Body, ["state"] = i.State, ["type"] = i.Type,
            ["archivedAt"] = i.ArchivedAt, ["dispatchedTeam"] = i.DispatchedTeam, ["dispatchedDeliverable"] = i.DispatchedDeliverable,
            ["dispatchedAt"] = i.DispatchedAt, ["inFlight"] = inFlight, ["createdAt"] = i.CreatedAt, ["updatedAt"] = i.UpdatedAt,
            ["dispatchCount"] = store.DispatchCount(i.Id),
            ["completedAt"] = work.CompletedAt, ["completedDeliverable"] = work.CompletedDeliverable, ["completedTeam"] = work.CompletedTeam,
            ["completedElsewhere"] = work.CompletedElsewhere, ["openWorkDeliverable"] = work.OpenWorkDeliverable, ["openWorkTeam"] = work.OpenWorkTeam,
            ["attachments"] = new JsonArray([.. BacklogFiles.List(DataDir, i.Label).Select(f => (JsonNode)new JsonObject
            {
                ["name"] = f.Name, ["size"] = f.Size, ["image"] = f.Image,
            })]),
            ["was"] = new JsonArray([.. was[i.Id].Select(w => (JsonNode)new JsonObject
            {
                ["label"] = BoardStore.Label(w.Number), ["importedAt"] = w.ImportedAt,
            })]),
        };
    }

    /// <summary>
    /// The old numbers the item's text names and what each is now (those of one team's imports when <paramref name="teamId"/>
    /// is given). One whose item still has that number needs no note and is left out; Now is null for a deleted item.
    /// </summary>
    private IReadOnlyList<(long Was, ItemRow? Now)> OldNumbersOf(ItemRow item, long? teamId = null)
    {
        var marks = store.NumbersInText(item.Id, teamId);
        var items = store.ItemsById([.. marks.Select(m => m.ItemId).OfType<long>()]);
        return [.. marks.Where(m => m.ItemId != m.Number).Select(m => (m.Number, m.ItemId is { } id ? items.GetValueOrDefault(id) : null))];
    }

    private ItemRow Save(ItemRow i)
    {
        store.SaveItem(i);
        return store.Item(i.Id)!;
    }

    private CardRow CardOr(long id) => store.Card(id) ?? throw new RpcException("no_such_card", $"there is no card {id}");

    private ItemRow ItemOr(long id) => store.Item(id) ?? throw new RpcException("no_such_item", $"there is no item {BoardStore.Label(id)}");

    private static string Note(string? note) => string.IsNullOrWhiteSpace(note) ? "" : $". Note: {note.Trim()}";

    private static string Required(string? s, string what) =>
        string.IsNullOrWhiteSpace(s) ? throw new RpcException("bad_params", $"{what} is needed") : s.Trim();

    /// <summary>The cards a call lists in <paramref name="name"/>: each its identifier (ENG-3, as board.list names it) or a whole number.</summary>
    private static IReadOnlyList<long> Ids(RpcArgs p, string name)
    {
        if (p[name] is not JsonArray a) throw p.Bad($"missing '{name}' (the card ids to clear)");
        var ids = new List<long>(a.Count);
        foreach (var n in a)
        {
            if (n is JsonValue v && v.TryGetValue<string>(out var text) && Ident.Read(text) is { Kind: null or IdentKind.Card } read) ids.Add(read.Number);
            else if (n is JsonValue w && RpcArgs.WholeNumber(w, out var l)) ids.Add(l);
            else throw p.Bad($"'{name}' holds card ids");
        }
        return ids;
    }
}
