using System.Globalization;
using Microsoft.Data.Sqlite;
using KeyRules = Yawble.Core.Teams.TeamKeys;

namespace Yawble.Core.Bus;

/// <summary>
/// The bus tables (0002_bus.sql) over one SQLite connection. Not thread-safe: the core opens one store and
/// <see cref="BusEngine"/> serialises every call through its gate, so the core stays the only writer.
/// Multi-statement changes go through <see cref="InTransaction{T}"/>, so a crash leaves either all or none.
/// The screens' reads go through <see cref="Reader"/>: a second store on a read-only connection of its own, which
/// the engine uses one read at a time without holding the gate.
/// </summary>
public sealed partial class BusStore : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly TimeProvider _clock;
    private SqliteTransaction? _tx;

    /// <summary>Set on a reader: the store it reads beside, which counts the reader's statements as its own.</summary>
    private readonly BusStore? _primary;
    private BusStore? _reader;
    private bool _readerAsked;

    /// <summary>The app's data folder, when known: a team's repository folder inside it is kept relative to it
    /// (<see cref="Teams.StoredPaths"/>). A reader takes its primary's.</summary>
    public string? AppDataRoot
    {
        get => _primary is null ? _appDataRoot : _primary.AppDataRoot;
        init => _appDataRoot = value is null ? null : Path.GetFullPath(value);
    }

    private readonly string? _appDataRoot;

    public BusStore(string connectionString, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _connection = Storage.Db.Open(connectionString);
    }

    private BusStore(BusStore primary, SqliteConnection connection)
    {
        _primary = primary;
        _clock = primary._clock;
        _connection = connection;
    }

    public void Dispose()
    {
        _reader?.Dispose();
        _connection.Dispose();
    }

    /// <summary>
    /// This store's reader: a store over the same database file on a read-only connection, opened at the first call and
    /// closed with this store. It has this store's clock, sees what is committed, and its statements count as this
    /// store's (<see cref="Queries"/>, <see cref="Statement"/>). Its <see cref="InTransaction{T}"/> is one consistent
    /// read of the database. Null when the database is not a file a second connection can open (it is in memory, or the
    /// read-only open fails): the caller then reads through this store. Not thread-safe: one caller at a time.
    /// </summary>
    internal BusStore? Reader(Action<string>? log = null)
    {
        if (_readerAsked || _primary is not null) return _reader;
        _readerAsked = true;
        var cs = new SqliteConnectionStringBuilder(_connection.ConnectionString);
        if (cs.Mode == SqliteOpenMode.Memory || cs.DataSource is "" or ":memory:") return null;
        try { _reader = new BusStore(this, Storage.Db.OpenReadOnly(_connection.ConnectionString)); }
        catch (SqliteException e) { log?.Invoke($"the screens read through the bus connection: a read-only connection could not be opened: {e.Message}"); }
        return _reader;
    }

    /// <summary>The connection string of this store's database.</summary>
    internal string ConnectionString => _connection.ConnectionString;

    public string Now() => _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);

    public TimeProvider Clock => _clock;

    public T InTransaction<T>(Func<T> work)
    {
        if (_tx is not null) return work();
        // A reader's transaction takes no write lock: it is one snapshot of the committed state.
        _tx = _primary is null ? _connection.BeginTransaction() : _connection.BeginTransaction(deferred: true);
        try
        {
            var result = work();
            _tx.Commit();
            return result;
        }
        catch
        {
            _tx.Rollback();
            throw;
        }
        finally
        {
            _tx.Dispose();
            _tx = null;
        }
    }

    public void InTransaction(Action work) => InTransaction(() => { work(); return 0; });

    // ---- teams and members ----

    /// <summary>
    /// A new team's row with its uid (a UUIDv7 of now) and its key: <paramref name="key"/> as checked by the caller
    /// (stored upper case), or the suggestion for the name. <paramref name="uid"/> when the caller made it already.
    /// <paramref name="folder"/>: the team's folder name as the caller chose it (<see cref="Yawble.Core.Teams.TeamFolderNames.Pick"/>);
    /// null: the name, with a digit added when another team has that folder.
    /// </summary>
    public long CreateTeam(string name, string? key = null, bool keyConfirmed = false, Guid? uid = null, string? folder = null)
    {
        name = TeamNames.Normalize(name);
        var now = Now();
        var k = key?.Trim().ToUpperInvariant() ?? KeyRules.Suggest(name, KeyTaken);
        var f = folder ?? Yawble.Core.Teams.TeamFolderNames.Pick(name, FolderTaken);
        return Scalar<long>("INSERT INTO teams (name, created_at, uid, key, key_confirmed, folder) VALUES ($n, $t, $u, $k, $c, $f) RETURNING id;",
            ("$n", name), ("$t", now), ("$u", KeyRules.UidBytes(uid ?? KeyRules.NewUid(_clock.GetUtcNow()))), ("$k", k), ("$c", keyConfirmed ? 1 : 0), ("$f", f));
    }

    /// <summary>Whether a team has this folder name (ignoring case).</summary>
    public bool FolderTaken(string folder) =>
        Scalar<long>("SELECT count(*) FROM teams WHERE folder = $f COLLATE NOCASE;", ("$f", folder)) > 0;

    /// <param name="givenName">The member's first name (0046 members.given_name): the words after its job word, or null.</param>
    public MemberRef AddMember(long teamId, string name, MemberRole role, string cli = "claude", string? givenName = null)
    {
        var id = Scalar<long>(
            "INSERT INTO members (team_id, name, role, cli, created_at, given_name) VALUES ($team, $n, $r, $cli, $t, $g) RETURNING id;",
            ("$team", teamId), ("$n", name), ("$r", role == MemberRole.Manager ? "manager" : "member"), ("$cli", cli), ("$t", Now()),
            ("$g", string.IsNullOrWhiteSpace(givenName) ? null : givenName.Trim()));
        return Member(id)!;
    }

    public MemberRef? Member(long id) => Members("WHERE m.id = $id", ("$id", id)).SingleOrDefault();

    public MemberRef? Member(string team, string name) =>
        Members("WHERE t.name = $t AND m.name = $n", ("$t", team), ("$n", name)).SingleOrDefault();

    public MemberRef? MemberBySubscriber(string qualified)
    {
        var slash = qualified.IndexOf('/');
        return slash <= 0 ? null : Member(qualified[..slash], qualified[(slash + 1)..]);
    }

    public IReadOnlyList<MemberRef> TeamMembers(long teamId) => Members("WHERE m.team_id = $t", ("$t", teamId));

    public IReadOnlyList<MemberRef> AllMembers() => Members("");

    private List<MemberRef> Members(string where, params (string, object?)[] args)
    {
        using var cmd = Command(
            $"SELECT m.id, m.team_id, t.name, m.name, m.role FROM members m JOIN teams t ON t.id = m.team_id {where} ORDER BY m.id;", args);
        using var r = cmd.ExecuteReader();
        var list = new List<MemberRef>();
        while (r.Read())
        {
            list.Add(new MemberRef(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3),
                r.GetString(4) == "manager" ? MemberRole.Manager : MemberRole.Member));
        }
        return list;
    }

    // ---- the log ----

    /// <summary>
    /// Appends a message. Correlation and depth come from the cause, read inside the same transaction;
    /// a root correlates to its own seq and has depth 0.
    /// </summary>
    public Message Append(NewMessage message) => InTransaction(() =>
    {
        long correlation = 0;
        var depth = 0;
        if (message.CausationSeq is { } cause)
        {
            var parent = Find(cause) ?? throw new BusRefusal("no_such_cause", $"message {cause} does not exist");
            correlation = parent.CorrelationId;
            depth = parent.Depth + 1;
        }
        var at = _clock.GetUtcNow();
        var (via, user) = Stamp(message);
        // The chain's origin: the cause's (rows from before 0015 have none, so the cause itself stands in), or this one.
        long? originSeq = null;
        string? originVia = via, originUser = user;
        if (message.CausationSeq is { } c)
        {
            using var cmd = Command("SELECT coalesce(origin_seq, seq), coalesce(origin_via, via), coalesce(origin_user, user_name) FROM messages WHERE seq = $c;", ("$c", c));
            using var r = cmd.ExecuteReader();
            if (r.Read())
            {
                originSeq = r.GetInt64(0);
                originVia = r.IsDBNull(1) ? null : r.GetString(1);
                originUser = r.IsDBNull(2) ? null : r.GetString(2);
            }
        }
        var seq = Scalar<long>(
            """
            INSERT INTO messages (type, payload, source, correlation_id, causation_seq, depth, occurred_at, via, user_name, origin_seq, origin_via, origin_user)
            VALUES ($type, $payload, $source, $corr, $cause, $depth, $at, $via, $user, $oseq, $ovia, $ouser) RETURNING seq;
            """,
            ("$type", message.Type), ("$payload", message.Payload), ("$source", message.Source), ("$corr", correlation),
            ("$cause", message.CausationSeq), ("$depth", depth), ("$at", at.ToString("O", CultureInfo.InvariantCulture)),
            ("$via", via), ("$user", user), ("$oseq", originSeq), ("$ovia", originVia), ("$ouser", originUser));
        if (message.CausationSeq is null)
        {
            correlation = seq;
            Exec("UPDATE messages SET correlation_id = $s, origin_seq = $s WHERE seq = $s;", ("$s", seq));
        }
        NoteInDeliverable(seq, correlation, message.Type, message.Source, at.ToString("O", CultureInfo.InvariantCulture));
        return new Message(seq, message.Type, message.Payload, message.Source, correlation, message.CausationSeq, depth, at);
    });

    /// <summary>
    /// How a message came in and who is behind it (0015_provenance.sql). The person's own messages carry the call's
    /// actor (the window, a cloud viewer, the Concierge); a trigger's fire carries whoever pressed Run now, else whoever
    /// last saved the trigger; agents and the app carry no person (their chain's origin does).
    /// </summary>
    private (string Via, string? User) Stamp(NewMessage message)
    {
        if (message.Source == MessageTypes.PersonSource)
        {
            var actor = Provenance.Actor.Current ?? Provenance.Actor.Window;
            return (actor.Via, actor.User);
        }
        if (message.Source.StartsWith(BusEngine.TriggerSourcePrefix, StringComparison.Ordinal))
        {
            var savedBy = long.TryParse(message.Source[BusEngine.TriggerSourcePrefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                ? Scalar<string?>("SELECT saved_by FROM triggers WHERE id = $id;", ("$id", id))
                : null;
            return (Provenance.Actor.Trigger, Provenance.Actor.Current?.User ?? savedBy);
        }
        return message.Source == MessageTypes.HostSource ? (Provenance.Actor.Host, null) : (Provenance.Actor.Agent, null);
    }

    /// <summary>Who and how for one message, and its chain's origin (null for a row from before 0015).</summary>
    public MessageProvenance? ProvenanceOf(long seq)
    {
        using var cmd = Command("SELECT via, user_name, origin_seq, origin_via, origin_user FROM messages WHERE seq = $s;", ("$s", seq));
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        static string? S(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
        return new MessageProvenance(S(r, 0), S(r, 1), r.IsDBNull(2) ? null : r.GetInt64(2), S(r, 3), S(r, 4));
    }

    public Message? Find(long seq) => Messages("WHERE seq = $s", ("$s", seq)).SingleOrDefault();

    public IReadOnlyList<Message> Deliverable(long correlation) => Messages("WHERE correlation_id = $c", ("$c", correlation));

    public IReadOnlyList<Message> AllMessages() => Messages("");

    /// <summary>What the person told the members of a team, in any deliverable (their stored instructions), oldest first.</summary>
    public IReadOnlyList<Message> PersonMessagesToTeam(string team) =>
        Messages("WHERE source = $p AND type LIKE $instr ESCAPE '!'", ("$p", MessageTypes.PersonSource), ("$instr", MessageTypes.InstructionPrefix + Like(team) + "/%"));

    /// <summary>
    /// A team's latest messages, oldest first: what its members published and what they were told (the Concierge's
    /// view of recent activity).
    /// </summary>
    public IReadOnlyList<Message> RecentTeamMessages(string team, int limit) =>
        Messages("WHERE seq IN (SELECT seq FROM messages WHERE source LIKE $src ESCAPE '!' OR type LIKE $instr ESCAPE '!' ORDER BY seq DESC LIMIT $n)",
            ("$src", Like(team) + "/%"), ("$instr", MessageTypes.InstructionPrefix + Like(team) + "/%"), ("$n", Math.Clamp(limit, 1, 200)));

    /// <summary>Each member's newest report in a team (progress, blocked, needs a decision, completed, handed back,
    /// failed), by member name: what the member last said about its work.</summary>
    public IReadOnlyDictionary<string, Message> LatestReports(string team)
    {
        string[] reports = [MessageTypes.Progress, MessageTypes.Blocked, MessageTypes.NeedsDecision, MessageTypes.Completed, MessageTypes.Handback, MessageTypes.Failed];
        var names = reports.Select((_, i) => "$r" + i).ToArray();
        var args = reports.Select((t, i) => (names[i], (object?)t)).Append(("$src", Like(team) + "/%")).ToArray();
        var list = Messages($"WHERE seq IN (SELECT max(seq) FROM messages WHERE source LIKE $src ESCAPE '!' AND type IN ({string.Join(", ", names)}) GROUP BY source)", args);
        return list.ToDictionary(m => m.Source[(m.Source.IndexOf('/') + 1)..], StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The kinds of message that set a member's card status line (BusEngine's handback, blocked, report and declare).</summary>
    public static readonly IReadOnlyList<string> StatusLineTypes =
        [MessageTypes.Handback, MessageTypes.Blocked, MessageTypes.Progress, MessageTypes.NeedsDecision, MessageTypes.DeliverableCompleted];

    /// <summary>
    /// A member's newest message of the <see cref="StatusLineTypes"/> since the member was made (so a member removed
    /// and made again under the same name starts blank); null when it has said nothing. One row at most.
    /// </summary>
    public Message? LastStatusReport(MemberRef member)
    {
        var names = StatusLineTypes.Select((_, i) => "$t" + i).ToArray();
        var args = StatusLineTypes.Select((t, i) => (names[i], (object?)t)).Append(("$src", member.Qualified)).Append(("$id", member.Id)).ToArray();
        return Messages($"WHERE seq IN (SELECT seq FROM messages WHERE source = $src AND type IN ({string.Join(", ", names)}) "
            + "AND occurred_at >= (SELECT created_at FROM members WHERE id = $id) ORDER BY seq DESC LIMIT 1)", args).SingleOrDefault();
    }

    /// <summary>
    /// A page of the log for the Monitor: with <paramref name="after"/> 0, the newest <paramref name="limit"/> messages;
    /// otherwise the oldest <paramref name="limit"/> after it. Oldest first either way.
    /// </summary>
    public IReadOnlyList<Message> MessagesPage(long after, int limit)
    {
        var n = Math.Clamp(limit, 1, 500);
        return after <= 0
            ? Messages("WHERE seq IN (SELECT seq FROM messages ORDER BY seq DESC LIMIT $n)", ("$n", n))
            : Messages("WHERE seq IN (SELECT seq FROM messages WHERE seq > $a ORDER BY seq LIMIT $n)", ("$a", after), ("$n", n));
    }

    /// <summary>The oldest <paramref name="limit"/> messages after <paramref name="after"/>, oldest first (the board's projector).</summary>
    public IReadOnlyList<Message> MessagesFrom(long after, int limit) =>
        Messages("WHERE seq IN (SELECT seq FROM messages WHERE seq > $a ORDER BY seq LIMIT $n)", ("$a", after), ("$n", Math.Clamp(limit, 1, 1000)));

    /// <summary>A literal for LIKE ... ESCAPE '!'.</summary>
    private static string Like(string s) => s.Replace("!", "!!").Replace("%", "!%").Replace("_", "!_");

    public long MaxSeq() => Scalar<long?>("SELECT max(seq) FROM messages;") ?? 0;

    public IReadOnlyList<Message> MessagesAfter(long position, long upTo, IReadOnlyCollection<string> types)
    {
        if (types.Count == 0) return [];
        var names = types.Select((_, i) => "$ty" + i).ToArray();
        var args = new List<(string, object?)> { ("$p", position), ("$u", upTo) };
        args.AddRange(types.Select((t, i) => (names[i], (object?)t)));
        return Messages($"WHERE seq > $p AND seq <= $u AND type IN ({string.Join(",", names)})", [.. args]);
    }

    /// <summary>
    /// Keeps the deliverable's row (deliverable_heads) and its teams (deliverable_teams) in step with the message just
    /// appended, in the append's transaction: the lists of deliverables and the expiry sweep read those rows, so their
    /// cost follows the number of deliverables and not the number of messages. The tests on the type and the source are
    /// SQLite's own, the ones the migration that fills the tables uses.
    /// </summary>
    private void NoteInDeliverable(long seq, long correlation, string type, string source, string at)
    {
        Exec(
            """
            INSERT INTO deliverable_heads (id, first_at, last_at, n, max_seq, last_end, last_instr, first_member)
            VALUES ($c, $at, $at, 1, $s,
                    CASE WHEN $type IN ($done, $closed, $expired) THEN $s END,
                    CASE WHEN $type LIKE 'agent.instruction.%' THEN $s END,
                    CASE WHEN instr($source, '/') > 0 THEN $s END)
            ON CONFLICT(id) DO UPDATE SET
                first_at = min(first_at, excluded.first_at), last_at = max(last_at, excluded.last_at), n = n + 1,
                max_seq = max(max_seq, excluded.max_seq),
                last_end = coalesce(excluded.last_end, last_end), last_instr = coalesce(excluded.last_instr, last_instr),
                first_member = coalesce(first_member, excluded.first_member);
            """,
            ("$c", correlation), ("$at", at), ("$s", seq), ("$type", type), ("$source", source),
            ("$done", MessageTypes.DeliverableCompleted), ("$closed", MessageTypes.DeliverableClosed), ("$expired", MessageTypes.DeliverableExpired));
        Exec(
            """
            INSERT OR IGNORE INTO deliverable_teams (team, deliverable, team_id)
            SELECT n.team, $c, (SELECT id FROM teams WHERE name = n.team) FROM (
                SELECT lower(substr($source, 1, instr($source, '/') - 1)) AS team WHERE instr($source, '/') > 1
                UNION
                SELECT lower(substr(substr($type, 19), 1, instr(substr($type, 19), '/') - 1))
                WHERE $type LIKE 'agent.instruction.%' AND instr(substr($type, 19), '/') > 1) n;
            """,
            ("$c", correlation), ("$type", type), ("$source", source));
    }

    /// <summary>
    /// Declared complete, closed by a person or expired: the deliverable has ended (new activity reopens it). Its newest
    /// end is newer than its newest instruction. One row read.
    /// </summary>
    public bool DeliverableEnded(long correlation) =>
        Scalar<long>("SELECT count(*) FROM deliverable_heads WHERE id = $c AND last_end IS NOT NULL AND (last_instr IS NULL OR last_instr < last_end);",
            ("$c", correlation)) > 0;

    /// <summary>The deliverables that touched a team, newest activity first: id, first and last time, message count.</summary>
    public IReadOnlyList<(long Id, DateTimeOffset First, DateTimeOffset Last, int Count)> DeliverablesOf(string team, int limit)
    {
        using var cmd = Command(
            """
            SELECT h.id, h.first_at, h.last_at, h.n FROM deliverable_heads h
            WHERE h.id IN (SELECT t.deliverable FROM deliverable_teams t WHERE t.team_id = (SELECT id FROM teams WHERE name = $team))
            ORDER BY h.max_seq DESC LIMIT $n;
            """,
            ("$team", team), ("$n", limit));
        using var r = cmd.ExecuteReader();
        var list = new List<(long, DateTimeOffset, DateTimeOffset, int)>();
        while (r.Read())
            list.Add((r.GetInt64(0), DateTimeOffset.Parse(r.GetString(1), CultureInfo.InvariantCulture), DateTimeOffset.Parse(r.GetString(2), CultureInfo.InvariantCulture), r.GetInt32(3)));
        return list;
    }

    /// <summary>The open deliverables that touched a team (not ended, as <see cref="DeliverableEnded"/> reads it), oldest first. One statement.</summary>
    public IReadOnlyList<long> OpenDeliverablesOf(string team)
    {
        using var cmd = Command(
            """
            SELECT h.id FROM deliverable_heads h
            WHERE h.id IN (SELECT t.deliverable FROM deliverable_teams t WHERE t.team_id = (SELECT id FROM teams WHERE name = $team)) AND NOT (h.last_end IS NOT NULL AND (h.last_instr IS NULL OR h.last_instr < h.last_end))
            ORDER BY h.id;
            """,
            ("$team", team));
        using var r = cmd.ExecuteReader();
        var list = new List<long>();
        while (r.Read()) list.Add(r.GetInt64(0));
        return list;
    }

    /// <summary>Wakes asked for in this deliverable that have not fired.</summary>
    public int OpenWakes(long correlation) =>
        (int)Scalar<long>("SELECT count(*) FROM wakes w JOIN messages m ON m.seq = w.causation_seq WHERE w.fired_seq IS NULL AND m.correlation_id = $c;", ("$c", correlation));

    /// <summary>Cancels the deliverable's wakes that have not fired (fired_seq 0: cancelled, never fired).</summary>
    public int CancelWakes(long correlation)
    {
        using var cmd = Command("UPDATE wakes SET fired_seq = 0 WHERE fired_seq IS NULL AND causation_seq IN (SELECT seq FROM messages WHERE correlation_id = $c);", ("$c", correlation));
        return cmd.ExecuteNonQuery();
    }

    /// <summary>The newest <paramref name="limit"/> messages of a type, oldest first.</summary>
    public IReadOnlyList<Message> RecentOfType(string type, int limit) =>
        Messages("WHERE seq IN (SELECT seq FROM messages WHERE type = $t ORDER BY seq DESC LIMIT $n)", ("$t", type), ("$n", limit));

    public bool DeliverableDeclared(long correlation) =>
        Scalar<long>("SELECT count(*) FROM messages WHERE correlation_id = $c AND type = $t;",
            ("$c", correlation), ("$t", MessageTypes.DeliverableCompleted)) > 0;

    private List<Message> Messages(string where, params (string, object?)[] args)
    {
        using var cmd = Command(
            $"SELECT seq, type, payload, source, correlation_id, causation_seq, depth, occurred_at FROM messages {where} ORDER BY seq;", args);
        using var r = cmd.ExecuteReader();
        var list = new List<Message>();
        while (r.Read())
        {
            list.Add(new Message(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4),
                r.IsDBNull(5) ? null : r.GetInt64(5), r.GetInt32(6),
                DateTimeOffset.Parse(r.GetString(7), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)));
        }
        return list;
    }

    // ---- subscriptions and cursors ----

    public void Subscribe(string subscriber, string type) =>
        Exec("INSERT OR IGNORE INTO subscriptions (subscriber, type) VALUES ($s, $t);", ("$s", subscriber), ("$t", type));

    public IReadOnlyDictionary<string, IReadOnlyList<string>> Subscriptions()
    {
        using var cmd = Command("SELECT subscriber, type FROM subscriptions ORDER BY subscriber, type;");
        using var r = cmd.ExecuteReader();
        var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        while (r.Read())
        {
            if (!map.TryGetValue(r.GetString(0), out var list)) map[r.GetString(0)] = list = [];
            list.Add(r.GetString(1));
        }
        return map.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<string>)kv.Value, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>A new subscriber starts at the current end of the log: it is not woken by history.</summary>
    public void InitCursor(string subscriber) =>
        Exec("INSERT OR IGNORE INTO cursors (subscriber, position) VALUES ($s, (SELECT coalesce(max(seq), 0) FROM messages));",
            ("$s", subscriber));

    public long Cursor(string subscriber) =>
        Scalar<long?>("SELECT position FROM cursors WHERE subscriber = $s;", ("$s", subscriber)) ?? 0;

    /// <summary>A subscriber whose cursor is before the end of the log, with the types it is subscribed to.</summary>
    public sealed record BehindSubscriber(string Subscriber, long Position, IReadOnlyList<string> Types);

    /// <summary>
    /// The subscribers whose cursor is before <paramref name="end"/>, in subscriber order, each with its position (0
    /// without a cursor) and its types. One statement, whatever the number of subscribers; empty when all are at the end.
    /// </summary>
    public IReadOnlyList<BehindSubscriber> Behind(long end)
    {
        using var cmd = Command(
            """
            SELECT s.subscriber, s.type, coalesce(c.position, 0)
            FROM subscriptions s LEFT JOIN cursors c ON c.subscriber = s.subscriber
            WHERE coalesce(c.position, 0) < $end
            ORDER BY s.subscriber, s.type;
            """, ("$end", end));
        using var r = cmd.ExecuteReader();
        var order = new List<string>();
        var map = new Dictionary<string, (long Position, List<string> Types)>(StringComparer.OrdinalIgnoreCase);
        while (r.Read())
        {
            if (!map.TryGetValue(r.GetString(0), out var entry))
            {
                map[r.GetString(0)] = entry = (r.GetInt64(2), []);
                order.Add(r.GetString(0));
            }
            entry.Types.Add(r.GetString(1));
        }
        return [.. order.Select(s => new BehindSubscriber(s, map[s].Position, map[s].Types))];
    }

    /// <summary>Moves every subscriber's cursor that is before <paramref name="end"/> to it, in one statement.</summary>
    public void AdvanceCursors(long end) =>
        Exec("""
             INSERT INTO cursors (subscriber, position)
             SELECT DISTINCT s.subscriber, $end FROM subscriptions s LEFT JOIN cursors c ON c.subscriber = s.subscriber
             WHERE coalesce(c.position, 0) < $end
             ON CONFLICT(subscriber) DO UPDATE SET position = max(position, excluded.position);
             """, ("$end", end));

    public void AdvanceCursor(string subscriber, long position) =>
        Exec("""
             INSERT INTO cursors (subscriber, position) VALUES ($s, $p)
             ON CONFLICT(subscriber) DO UPDATE SET position = max(position, excluded.position);
             """, ("$s", subscriber), ("$p", position));

    // ---- pending deliveries ----

    public void AddPending(string subscriber, long seq) =>
        Exec("INSERT OR IGNORE INTO pending_deliveries (subscriber, seq) VALUES ($s, $q);", ("$s", subscriber), ("$q", seq));

    /// <summary>
    /// A pending delivery with what the scheduler asks of its message, read with the row so that no question about a
    /// row costs a statement: the message's type, source and cause; for a hand-back, the run its payload names
    /// (<paramref name="HandbackRun"/>, null when it names none); and whether it is a retro item (<see cref="RetroOf(Message)"/>).
    /// </summary>
    public sealed record PendingRow(string Subscriber, long Seq, bool Started, long? RunId, long Correlation,
        string Type, string Source, long? Causation, long? HandbackRun, bool Retro);

    public IReadOnlyList<PendingRow> Pending(string? subscriber = null, bool? started = null)
    {
        var where = new List<string>();
        if (subscriber is not null) where.Add("p.subscriber = $s");
        if (started is not null) where.Add("p.started = $st");
        using var cmd = Command(
            $"""
             SELECT p.subscriber, p.seq, p.started, p.run_id, m.correlation_id, m.type, m.source, m.causation_seq,
                    CASE WHEN m.type = $hb OR instr(m.payload, '"retroOf"') > 0 OR instr(m.payload, '"lessonsReview"') > 0 OR instr(m.payload, '"testHealthReview"') > 0 THEN m.payload END
             FROM pending_deliveries p JOIN messages m ON m.seq = p.seq
             {(where.Count == 0 ? "" : "WHERE " + string.Join(" AND ", where))}
             ORDER BY p.seq;
             """, ("$s", subscriber), ("$st", started is true ? 1 : 0), ("$hb", MessageTypes.Handback));
        using var r = cmd.ExecuteReader();
        var list = new List<PendingRow>();
        while (r.Read())
        {
            // The payload comes only with a hand-back or a possible retro item: the two kinds whose payload is asked.
            var type = r.GetString(5);
            var payload = r.IsDBNull(8) ? null : r.GetString(8);
            list.Add(new PendingRow(r.GetString(0), r.GetInt64(1), r.GetInt64(2) != 0, r.IsDBNull(3) ? null : r.GetInt64(3), r.GetInt64(4),
                type, r.GetString(6), r.IsDBNull(7) ? null : r.GetInt64(7),
                payload is not null && type == MessageTypes.Handback ? HandbackRunOf(payload) : null,
                payload is not null && (RetroOf(type, payload) is not null || LessonsReviewOf(type, payload) is not null || TestHealthReviewOf(type, payload) is not null)));
        }
        return list;
    }

    /// <summary>The run a hand-back's payload names (runId); null when it names none or is not a JSON object.</summary>
    private static long? HandbackRunOf(string payload)
    {
        try
        {
            return System.Text.Json.Nodes.JsonNode.Parse(payload) is System.Text.Json.Nodes.JsonObject o
                && o["runId"] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<long>(out var runId) ? runId : null;
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    public void StartPending(string subscriber, long seq, long runId) =>
        Exec("UPDATE pending_deliveries SET started = 1, run_id = $r WHERE subscriber = $s AND seq = $q;",
            ("$r", runId), ("$s", subscriber), ("$q", seq));

    public void RemovePendingOfRun(long runId) =>
        Exec("DELETE FROM pending_deliveries WHERE run_id = $r;", ("$r", runId));

    // ---- runs ----

    public sealed record RunRow(
        long Id, long MemberId, long QueueId, long CausationSeq, long CorrelationId, int Items, string State,
        string QueuedAt, string StartedAt, string? EndedAt, string? Reason, string? FailureClass = null);

    public long InsertRun(long memberId, long queueId, long causation, long correlation, int items, string queuedAt) =>
        Scalar<long>(
            """
            INSERT INTO runs (member_id, queue_id, causation_seq, correlation_id, items, state, queued_at, started_at)
            VALUES ($m, $q, $c, $corr, $i, 'running', $qa, $sa) RETURNING id;
            """,
            ("$m", memberId), ("$q", queueId), ("$c", causation), ("$corr", correlation), ("$i", items), ("$qa", queuedAt), ("$sa", Now()));

    /// <summary>
    /// Records every item <paramref name="runId"/> carries, position 0 first (the run's causation), in the order given.
    /// Called in the transaction that inserts the run.
    /// </summary>
    public void InsertRunItems(long runId, IReadOnlyList<long> seqs)
    {
        for (var i = 0; i < seqs.Count; i++)
            Exec("INSERT INTO run_items (run_id, position, seq) VALUES ($r, $p, $s);", ("$r", runId), ("$p", i), ("$s", seqs[i]));
    }

    /// <summary>The items <paramref name="runId"/> carried, by position. For diagnostics.</summary>
    public IReadOnlyList<long> RunItems(long runId)
    {
        using var cmd = Command("SELECT seq FROM run_items WHERE run_id = $r ORDER BY position;", ("$r", runId));
        using var r = cmd.ExecuteReader();
        var list = new List<long>();
        while (r.Read()) list.Add(r.GetInt64(0));
        return list;
    }

    public void EndRun(long runId, string state, string? reason) =>
        Exec("UPDATE runs SET state = $st, ended_at = $t, reason = $r WHERE id = $id AND state = 'running';",
            ("$st", state), ("$t", Now()), ("$r", reason), ("$id", runId));

    private const string RunColumns =
        "id, member_id, queue_id, causation_seq, correlation_id, items, state, queued_at, started_at, ended_at, reason, failure_class";

    public IReadOnlyList<RunRow> Runs(string? state = null) =>
        ReadRuns(state is null ? "ORDER BY id" : "WHERE state = $st ORDER BY id", ("$st", state));

    /// <summary>These runs by id (the scheduler's live sandboxes): a primary-key lookup each, never the whole table.</summary>
    public IReadOnlyList<RunRow> RunsById(IEnumerable<long> ids) =>
        ReadRuns("WHERE id IN (SELECT value FROM json_each($ids)) ORDER BY id", ("$ids", "[" + string.Join(",", ids) + "]"));

    /// <summary>
    /// The newest run of each member of a team, by member id (a member that never ran has no entry). Reads one row
    /// per member through ix_runs_member(member_id, id), however long the run history is.
    /// </summary>
    public IReadOnlyDictionary<long, RunRow> LastRuns(long teamId) =>
        ReadRuns(
            """
            WHERE id IN (SELECT max(id) FROM runs
                         WHERE member_id IN (SELECT id FROM members WHERE team_id = $t) GROUP BY member_id)
            """, ("$t", teamId)).ToDictionary(r => r.MemberId);

    /// <summary>A run's wait for a slot: who ran, when it joined the queue and when it started.</summary>
    public sealed record RunWait(long Id, long MemberId, string QueuedAt, string StartedAt);

    /// <summary>
    /// The runs made after run <paramref name="afterId"/>, oldest first. A run's member, queue time and start time are
    /// written once, at admission, so a reader that keeps totals needs only the rows it has not seen.
    /// </summary>
    public IReadOnlyList<RunWait> RunWaitsAfter(long afterId)
    {
        using var cmd = Command("SELECT id, member_id, queued_at, started_at FROM runs WHERE id > $a ORDER BY id;", ("$a", afterId));
        using var r = cmd.ExecuteReader();
        var list = new List<RunWait>();
        while (r.Read()) list.Add(new RunWait(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3)));
        return list;
    }

    private List<RunRow> ReadRuns(string tail, params (string Name, object? Value)[] args)
    {
        using var cmd = Command($"SELECT {RunColumns} FROM runs {tail};", args);
        using var r = cmd.ExecuteReader();
        var list = new List<RunRow>();
        while (r.Read())
        {
            list.Add(new RunRow(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt32(5),
                r.GetString(6), r.GetString(7), r.GetString(8), r.IsDBNull(9) ? null : r.GetString(9), r.IsDBNull(10) ? null : r.GetString(10),
                r.IsDBNull(11) ? null : r.GetString(11)));
        }
        return list;
    }

    public long RunningCount() => Scalar<long>("SELECT count(*) FROM runs WHERE state = 'running';");

    // ---- the global run queue ----

    /// <summary>Kind: "run" or "interactive" (0008): both wait in the one FIFO for a global slot.</summary>
    public sealed record QueueRow(long Id, long MemberId, string EnqueuedAt, string Kind = QueueKinds.Run);

    public void Enqueue(long memberId) =>
        Exec("INSERT OR IGNORE INTO run_queue (member_id, enqueued_at) VALUES ($m, $t);", ("$m", memberId), ("$t", Now()));

    public IReadOnlyList<QueueRow> Queue()
    {
        using var cmd = Command("SELECT id, member_id, enqueued_at, kind FROM run_queue ORDER BY id;");
        using var r = cmd.ExecuteReader();
        var list = new List<QueueRow>();
        while (r.Read()) list.Add(new QueueRow(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3)));
        return list;
    }

    public void Dequeue(long queueId) => Exec("DELETE FROM run_queue WHERE id = $id;", ("$id", queueId));

    // ---- plumbing ----

    /// <summary>
    /// How many rows this store's connection has inserted, updated or deleted since it opened (SQLite's own count, read
    /// without a statement). It moves only when a statement changes a row, so two equal readings mean nothing was written between them.
    /// </summary>
    internal long RowChanges => SQLitePCL.raw.sqlite3_total_changes(_connection.Handle);

    /// <summary>How many statements this store has run (tests count a read's queries: the no-N+1 check).</summary>
    public long Queries => Interlocked.Read(ref _queries);
    private long _queries;

    /// <summary>Called with the text of each statement this store runs (tests read the plans of a read's statements).</summary>
    internal Action<string>? Statement { get; set; }

    private SqliteCommand Command(string sql, params (string Name, object? Value)[] args)
    {
        var counted = _primary ?? this;
        Interlocked.Increment(ref counted._queries);
        counted.Statement?.Invoke(sql);
        var cmd = _connection.CreateCommand();
        cmd.Transaction = _tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in args)
        {
            if (sql.Contains(name, StringComparison.Ordinal)) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }
        return cmd;
    }

    private void Exec(string sql, params (string, object?)[] args)
    {
        using var cmd = Command(sql, args);
        cmd.ExecuteNonQuery();
    }

    private T Scalar<T>(string sql, params (string, object?)[] args)
    {
        using var cmd = Command(sql, args);
        var value = cmd.ExecuteScalar();
        if (value is null or DBNull) return default!;
        var target = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        return (T)Convert.ChangeType(value, target, CultureInfo.InvariantCulture);
    }
}
