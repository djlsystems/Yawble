using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Bus;
using Yawble.Core.Storage;

namespace Yawble.Core.Integrations;

/// <summary>
/// What the asks an agent raises for the person have in common (a network host, a host tool, a folder): the database,
/// who may answer, the claim that lets one answer at a time through, the ask's event log, the team's Manager and the
/// tell that wakes an agent with the answer. Each ask service holds one, made for its own kind of request.
/// <para>
/// What is asked, when two requests are one ask, how long a refusal keeps quiet, the person's choices and what an
/// answer writes to the policy are each service's own.
/// </para>
/// </summary>
/// <param name="noun">The request in the words a person and an agent read: "network request", "tool request", "folder request".</param>
/// <param name="eventsTable">The table of the ask's events (ask_id, at, kind, by_user, via, detail); null for an ask that keeps none.</param>
internal sealed class PersonAsks(string connectionString, NetworkAskTell tell, TimeProvider clock, string noun, string? eventsTable = null)
{
    private readonly Lock _lock = new();
    // The asks an answer is being applied to: claimed before any policy write, so two answers at once (the window and a
    // cloud viewer) cannot both change the policy; the second is told the request is being answered.
    private readonly HashSet<long> _answering = [];

    // ------------------------------------------------------------------ who answers

    /// <summary>
    /// The person answering: at the window or a Cloud Link viewer (the window when no caller is set). Never an agent,
    /// the Concierge, a trigger or a paired program: for those it throws with <paramref name="refusal"/>.
    /// </summary>
    public static Provenance.Actor RequirePerson(string refusal)
    {
        var who = Provenance.Actor.Current ?? Provenance.Actor.Window;
        if (who.Via is not (Provenance.Actor.App or Provenance.Actor.Cloud)) throw new ArgumentException(refusal);
        return who;
    }

    /// <summary>The person answering this kind of request in Needs you (<see cref="RequirePerson"/>).</summary>
    public Provenance.Actor Person() => RequirePerson($"a {noun} is answered by the person, in Needs you");

    /// <summary>
    /// Claims the ask for one answer until the result is disposed. A second answer to the same ask meanwhile is refused:
    /// it is being answered already.
    /// </summary>
    public IDisposable Answering(long id)
    {
        lock (_lock)
            if (!_answering.Add(id)) throw new ArgumentException($"{noun} {id} is being answered already");
        return new Claim(this, id);
    }

    private sealed class Claim(PersonAsks asks, long id) : IDisposable
    {
        public void Dispose()
        {
            lock (asks._lock) asks._answering.Remove(id);
        }
    }

    /// <summary>What an answer to an ask that is not waiting (answered, closed, or never raised) is refused with.</summary>
    public ArgumentException NotWaiting(long id) => new($"{noun} {id} is not waiting");

    // ------------------------------------------------------------------ waking the agent

    /// <summary>Tells, in the ask's deliverable when it has one (else a new one); false when the member or team is gone.</summary>
    public async Task<bool> TellAsync(string team, string member, string text, long? causation, CancellationToken ct)
    {
        try
        {
            await tell(team, member, text, causation, ct);
            return true;
        }
        catch (BusRefusal) when (causation is not null)
        {
            try
            {
                await tell(team, member, text, null, ct);
                return true;
            }
            catch (BusRefusal) { return false; }
        }
        catch (BusRefusal) { return false; }
    }

    /// <summary>The name of the team's Manager, or null.</summary>
    public string? ManagerOf(long teamId) =>
        Scalar("SELECT name FROM members WHERE team_id = $t AND role = 'manager' LIMIT 1;", ("$t", teamId)) as string;

    // ------------------------------------------------------------------ the ask's events

    /// <summary>Adds one event of an ask to its log, at the clock's time; the detail is cut to 1000 characters.</summary>
    public void Event(SqliteConnection c, SqliteTransaction tx, long askId, string kind, string? by, string? via, string? detail) =>
        c.Exec(tx, $"INSERT INTO {EventsTable} (ask_id, at, kind, by_user, via, detail) VALUES ($a, $at, $k, $by, $via, $d);",
            ("$a", askId), ("$at", Stamp(clock.GetUtcNow())), ("$k", kind), ("$by", by), ("$via", via), ("$d", detail is null ? null : Clip(detail, 1000)));

    /// <summary>What happened to one ask, oldest first: (kind, at, by, via, detail).</summary>
    public IReadOnlyList<(string Kind, string At, string? By, string? Via, string? Detail)> Events(long askId)
    {
        using var c = Open();
        using var cmd = c.Command($"SELECT kind, at, by_user, via, detail FROM {EventsTable} WHERE ask_id = $a ORDER BY id;", ("$a", askId));
        using var r = cmd.ExecuteReader();
        var list = new List<(string, string, string?, string?, string?)>();
        while (r.Read()) list.Add((r.GetString(0), r.GetString(1), r.StringOrNull(2), r.StringOrNull(3), r.StringOrNull(4)));
        return list;
    }

    private string EventsTable => eventsTable ?? throw new InvalidOperationException($"a {noun} keeps no events");

    // ------------------------------------------------------------------ the store

    public SqliteConnection Open() => Storage.Db.Open(connectionString);

    public object? Scalar(string sql, params (string Name, object? Value)[] args)
    {
        using var c = Open();
        return c.Scalar(sql, args);
    }

    // ------------------------------------------------------------------ text and arguments

    /// <summary>
    /// Until when a refusal keeps the same request quiet: <paramref name="decidedAt"/> (the refusal's stored time, as a
    /// query read it) plus <paramref name="quiet"/>, or null when there is no refusal, its time does not parse, or the
    /// quiet time is over at <paramref name="now"/>.
    /// </summary>
    public static DateTimeOffset? QuietUntil(object? decidedAt, DateTimeOffset now, TimeSpan quiet) =>
        decidedAt is string stored
        && DateTimeOffset.TryParse(stored, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)
        && now - at < quiet
            ? at + quiet
            : null;

    /// <summary>A time as the ask tables store it: UTC, round-trip format.</summary>
    public static string Stamp(DateTimeOffset t) => t.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    /// <summary>The text, cut to <paramref name="max"/> characters with an ellipsis as the last one when it is longer.</summary>
    public static string Clip(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    /// <summary>The person's note with an answer: trimmed, at most 500 characters; null when there is none.</summary>
    public static string? CleanNote(string? note) => string.IsNullOrWhiteSpace(note) ? null : Clip(note.Trim(), 500);

    /// <summary>A whole number argument, given as a number or as text; null when absent or neither.</summary>
    public static long? OptLong(JsonObject? p, string name) =>
        p?[name] is JsonValue v && (v.TryGetValue<long>(out var l) || (v.TryGetValue<string>(out var s) && long.TryParse(s, CultureInfo.InvariantCulture, out l))) ? l : null;

    /// <summary>A text argument, trimmed; null when absent, not text, or blank.</summary>
    public static string? OptStr(JsonObject? p, string name) =>
        p?[name] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;
}
