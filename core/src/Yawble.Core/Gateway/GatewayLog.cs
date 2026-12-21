using System.Globalization;
using Microsoft.Data.Sqlite;
using Yawble.Core.Storage;

namespace Yawble.Core.Gateway;

/// <summary>Kinds of gateway event (stored in gateway_events.kind).</summary>
public static class GatewayEventKinds
{
    public const string Forward = "forward";
    public const string PathDenied = "path-denied";
    public const string HostDenied = "host-denied";
    public const string ConnectAllowed = "connect-allowed";
    public const string ConnectDenied = "connect-denied";
    public const string Unauthorized = "unauthorized";
    public const string UpstreamError = "upstream-error";
    public const string CredentialProblem = "credential-problem";
    public const string BadRequest = "bad-request";
    public const string Bus = "bus";

    /// <summary>The model API said "too many requests" (429): detail is when it said to come back (ISO 8601, UTC).</summary>
    public const string RateLimited = "rate-limited";

    /// <summary>A connection refused (503, closed) because the run's or every run's cap on open connections was reached.</summary>
    public const string ConnectionLimit = "connection-limit";

    /// <summary>A request read through Read the web (GET/HEAD over the gateway's TLS interception): full URL (masked), status, bytes.</summary>
    public const string ReadWeb = "read-web";

    /// <summary>A request inside a Read the web tunnel refused (another method, a body, a long URL, a bad certificate upstream, the cap).</summary>
    public const string ReadWebDenied = "read-web-denied";

    /// <summary>A client ended the TLS handshake with the gateway's stand-in certificate (it pins certificates, or does not trust the CA).</summary>
    public const string ReadWebHandshake = "read-web-handshake";

    /// <summary>A certificate check (OCSP/CRL) to a built-in host forwarded over plain http (CertCheckHosts): not a refusal.</summary>
    public const string CertCheck = "cert-check";
}

/// <summary>One host's Read the web requests for a team (<see cref="GatewayLog.ReadWebHosts(string, DateTimeOffset?)"/>).</summary>
public sealed record ReadWebHostTotal(string Host, long Requests, long Bytes);

/// <summary>One run's Read the web requests to one host (<see cref="GatewayLog.ReadWebGroups"/>): Member is "Team/Name".</summary>
public sealed record ReadWebGroup(long RunId, string Member, string Host, long Requests, long Refused, long Bytes, string FirstAt, string LastAt);

/// <summary>One decision of a run's gateway. Never carries a credential: tokens are logged as "Bearer &lt;redacted&gt;".</summary>
public sealed record GatewayEvent(
    long? RunId,
    string? Member,
    DateTimeOffset At,
    string Kind,
    bool Guardrail,
    string? Vhost = null,
    string? Method = null,
    string? Target = null,
    int? Status = null,
    string? Detail = null)
{
    /// <summary>How many times it happened: a host (plain http) or CONNECT (https) denied again in the same run adds to its first row (gateway_events.count).</summary>
    public int Count { get; init; } = 1;

    /// <summary>The response bytes a Read the web request passed back (gateway_events.bytes, 0081); null for other rows.</summary>
    public long? Bytes { get; init; }
}

/// <summary>
/// The gateway log (a refusal is a 403 and is logged to the agent's card): every denial, every
/// unauthorised call, every CONNECT and every upstream credential failure, in gateway_events. Bus calls and failed
/// forwards are written too, so a person can see what a run reached; a successful model request is written only the
/// first time per run and model vhost, and again after a credential problem or rate limit there (each request's usage is
/// a usage_events row). Observers (the card, tests) get each event as written.
/// </summary>
public sealed class GatewayLog(string connectionString, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _lock = new();

    public event Action<GatewayEvent>? Written;

    public DateTimeOffset Now => _clock.GetUtcNow();

    /// <summary>How many identical denials (run, kind, target) are written per window before the rest are only counted.</summary>
    public const int RepeatLimit = 5;

    public static readonly TimeSpan RepeatWindow = TimeSpan.FromMinutes(1);

    /// <summary>A span in words for the repeat summary: "1 min 5 s", "2 h 3 min", "3 d 4 h".</summary>
    internal static string Before(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        if (t.TotalDays >= 1) return $"{(int)t.TotalDays} d {t.Hours} h";
        if (t.TotalHours >= 1) return $"{(int)t.TotalHours} h {t.Minutes} min";
        if (t.TotalMinutes >= 1) return $"{(int)t.TotalMinutes} min {t.Seconds} s";
        return $"{t.Seconds} s";
    }

    private static readonly HashSet<string> Repeating = [GatewayEventKinds.PathDenied];
    private readonly Dictionary<(long?, string, string?), (DateTimeOffset Start, int Count)> _repeats = [];

    /// <summary>The run's host-denied row per host (gateway_events.id), which a repeat of that denial counts on.</summary>
    private readonly Dictionary<(long, string), long> _hostDenied = [];

    /// <summary>
    /// The run's connect-denied row per CONNECT authority (host:port, gateway_events.id), which a repeat counts on, and
    /// likewise its unauthorized row for a CONNECT refused for want of the run token (keyed by kind too, so the two
    /// stay separate rows). Its own map, so a host's plain-http (host-denied) and https (connect-denied) refusals stay
    /// separate rows.
    /// </summary>
    private readonly Dictionary<(long, string, string), long> _connectDenied = [];

    /// <summary>A refused CONNECT: off the allowlist (connect-denied) or without the run token (unauthorized, method CONNECT).</summary>
    private static bool IsConnectRefusal(GatewayEvent e) =>
        e.Kind == GatewayEventKinds.ConnectDenied
        || e.Kind == GatewayEventKinds.Unauthorized && string.Equals(e.Method, "CONNECT", StringComparison.OrdinalIgnoreCase);

    /// <summary>The run's connection-limit row per cap (its detail), which a repeat counts on: a flood is one row, not one per connection.</summary>
    private readonly Dictionary<(long, string), long> _limitRefused = [];

    /// <summary>The run's certificate-check row per host and status, which a repeat counts on.</summary>
    private readonly Dictionary<(long, string), long> _certChecks = [];

    /// <summary>
    /// Runs and model vhosts whose successful forward is written, with no credential problem or rate limit there since
    /// (which a later success must answer). Absent: the next 2xx forward on it is written.
    /// </summary>
    private readonly HashSet<(long, string)> _forwardWritten = [];

    /// <summary>A model vhost: one of the gateway's virtual hosts that forward to a model API (not the bus).</summary>
    public static bool IsModelVhost(string? vhost) => vhost is not null
        && (Vhosts.ProductionUpstreams.ContainsKey(vhost) || vhost.Equals(Vhosts.YawbleAgent, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Refusals a CLI makes on its own, every run, that say nothing (its telemetry and suggestion calls): the Codex
    /// analytics-events and plugins/suggested paths refused (403), and /backend-api/ps/mcp answered 401. Matched on the
    /// path (query apart).
    /// </summary>
    public static readonly IReadOnlyList<string> RoutinePaths = ["/analytics-events", "/plugins/suggested", "/backend-api/ps/mcp"];

    /// <summary>How long one row counts the routine refusals of a member (across its runs) before a new row is written.</summary>
    public static readonly TimeSpan RoutineWindow = TimeSpan.FromHours(1);

    /// <summary>The row a member's routine refusal (kind, vhost, method, path, status) is counted on, and when it was written.</summary>
    private readonly Dictionary<(string, string, string, string, string, int), (long Id, DateTimeOffset Start)> _routine = [];

    /// <summary>Whether <paramref name="e"/> is a routine refusal (<see cref="RoutinePaths"/>), and its key.</summary>
    private static (string, string, string, string, string, int)? RoutineKey(GatewayEvent e)
    {
        if (e.Status is not (401 or 403) || e.Kind is not (GatewayEventKinds.PathDenied or GatewayEventKinds.Forward or GatewayEventKinds.Unauthorized))
            return null;
        var target = e.Target ?? "";
        var q = target.IndexOf('?');
        var path = (q < 0 ? target : target[..q]).TrimEnd('/');
        if (!RoutinePaths.Any(r => path.Contains(r, StringComparison.OrdinalIgnoreCase))) return null;
        return ((e.Member ?? "").ToLowerInvariant(), e.Kind, (e.Vhost ?? "").ToLowerInvariant(), (e.Method ?? "").ToUpperInvariant(),
            path.ToLowerInvariant(), e.Status.Value);
    }

    public void Write(GatewayEvent e)
    {
        // A routine refusal is counted on the member's row for it from the last hour (any of its runs), not a row each.
        if (RoutineKey(e) is { } routine)
        {
            lock (_lock)
            {
                if (_routine.TryGetValue(routine, out var row) && e.At - row.Start < RoutineWindow && Increment(row.Id))
                {
                    Written?.Invoke(e);
                    return;
                }
                if (_routine.Count > 10_000) _routine.Clear();
                _routine[routine] = (Insert(e), e.At);
            }
            return;
        }

        if (IsConnectRefusal(e) && e.RunId is { } connectRun)
        {
            // The same CONNECT refused again in the run (a tool retrying https to a host off the allowlist, or without the
            // run token): one row, its count raised, as host-denied.
            var key = (connectRun, e.Kind, (e.Target ?? "").ToLowerInvariant());
            lock (_lock)
            {
                if (_connectDenied.TryGetValue(key, out var id) && Increment(id)) return;
                if (_connectDenied.Count > 10_000) _connectDenied.Clear();
                _connectDenied[key] = Insert(e);
            }
            return;
        }

        if (e.Kind == GatewayEventKinds.ConnectionLimit && e.RunId is { } limitRun)
        {
            // Connections refused at the cap come in floods (a tool opening sockets in a loop): one row per run and
            // cap, its count raised, as host-denied.
            var key = (limitRun, e.Detail ?? "");
            lock (_lock)
            {
                if (_limitRefused.TryGetValue(key, out var id) && Increment(id)) return;
                if (_limitRefused.Count > 10_000) _limitRefused.Clear();
                _limitRefused[key] = Insert(e);
            }
            return;
        }

        if (e.Kind == GatewayEventKinds.CertCheck && e.RunId is { } checkRun)
        {
            // Certificate checks come with every new https site: one row per run, host and status, its count raised.
            var key = (checkRun, $"{(e.Vhost ?? "").ToLowerInvariant()} {e.Status}");
            lock (_lock)
            {
                if (_certChecks.TryGetValue(key, out var id) && Increment(id)) return;
                if (_certChecks.Count > 10_000) _certChecks.Clear();
                _certChecks[key] = Insert(e);
            }
            return;
        }

        if (e.RunId is { } run && e.Vhost is { } vhost)
        {
            var key = (run, vhost.ToLowerInvariant());
            if (e.Kind == GatewayEventKinds.Forward && e.Status is >= 200 and < 300 && IsModelVhost(vhost))
            {
                // A run makes hundreds of model requests, each already a usage_events row. The first success per model
                // vhost is kept (it shows the credential swap), and the first after a credential problem or a rate limit
                // on that vhost: GatewayVerdicts.From reads that one as the problem having cleared.
                lock (_lock)
                {
                    if (!_forwardWritten.Add(key)) return;
                    if (_forwardWritten.Count > 10_000)
                    {
                        _forwardWritten.Clear();
                        _forwardWritten.Add(key);
                    }
                }
            }
            else if (e.Kind is GatewayEventKinds.CredentialProblem or GatewayEventKinds.RateLimited)
            {
                lock (_lock) _forwardWritten.Remove(key);
            }
            else if (e.Kind == GatewayEventKinds.HostDenied)
            {
                // The same host refused again in the run: one row, its count raised.
                lock (_lock)
                {
                    if (_hostDenied.TryGetValue(key, out var id) && Increment(id)) return;
                    if (_hostDenied.Count > 10_000) _hostDenied.Clear();
                    _hostDenied[key] = Insert(e);
                }
                return;
            }
        }

        // A tool that retries a refused path in a loop would write a row per try: half a million in one run. The first
        // few of each are written; the rest are counted, and the count is written as one row when the window ends (at
        // the next such denial). Host and CONNECT refusals are counted on one row per run above instead.
        GatewayEvent? summary = null;
        if (Repeating.Contains(e.Kind))
        {
            lock (_lock)
            {
                var key = (e.RunId, e.Kind, e.Target);
                if (_repeats.TryGetValue(key, out var seen) && e.At - seen.Start < RepeatWindow)
                {
                    _repeats[key] = (seen.Start, seen.Count + 1);
                    if (seen.Count >= RepeatLimit) return;
                }
                else
                {
                    // No clock time in the words (a reader in another zone would misread it): the minute is placed
                    // by how long before this row's own time it began.
                    if (seen.Count > RepeatLimit)
                        summary = e with { Detail = $"{e.Detail} (and {seen.Count - RepeatLimit} more like it in the minute that began {Before(e.At - seen.Start)} before this row, not logged one by one)" };
                    _repeats[key] = (e.At, 1);
                    if (_repeats.Count > 10_000) _repeats.Clear();
                }
            }
        }
        if (summary is not null) Insert(summary);
        Insert(e);
    }

    private long Insert(GatewayEvent e)
    {
        long id;
        lock (_lock)
        {
            using var connection = Storage.Db.OpenLog(connectionString);
            id = (long)connection.Scalar("""
                INSERT INTO gateway_events (run_id, member, at, kind, guardrail, vhost, method, target, status, detail, count, bytes)
                VALUES ($run, $member, $at, $kind, $guardrail, $vhost, $method, $target, $status, $detail, $count, $bytes);
                SELECT last_insert_rowid();
                """,
                ("$run", e.RunId),
                ("$member", e.Member),
                ("$at", e.At.ToString("O", CultureInfo.InvariantCulture)),
                ("$kind", e.Kind),
                ("$guardrail", e.Guardrail ? 1 : 0),
                ("$vhost", e.Vhost),
                ("$method", e.Method),
                ("$target", Truncate(e.Target, 2048)),
                ("$status", e.Status),
                ("$detail", Truncate(e.Detail, 4096)),
                ("$count", e.Count),
                ("$bytes", e.Bytes))!;
        }
        Written?.Invoke(e);
        return id;
    }

    /// <summary>Adds one to a row's count; false when the row is gone (the log was pruned), so the caller writes a new one.</summary>
    private bool Increment(long id)
    {
        lock (_lock)
        {
            using var connection = Storage.Db.OpenLog(connectionString);
            return connection.Exec("UPDATE gateway_events SET count = count + 1 WHERE id = $id;", ("$id", id)) == 1;
        }
    }

    /// <summary>One forwarded model request's usage, as the provider reported it (0015_provenance.sql usage_events).</summary>
    public void WriteUsage(string? runKey, long? runNumber, string? member, string vhost, string path, int status, Provenance.UsageReading u)
    {
        lock (_lock)
        {
            using var connection = Storage.Db.OpenLog(connectionString);
            connection.Exec("""
                INSERT INTO usage_events (at, run_key, run_number, member, vhost, path, status, model, input_tokens, output_tokens,
                                          cache_read_tokens, cache_write_tokens)
                VALUES ($at, $key, $run, $member, $vhost, $path, $status, $model, $in, $out, $cr, $cw);
                """,
                ("$at", _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture)),
                ("$key", runKey),
                ("$run", runNumber),
                ("$member", member),
                ("$vhost", vhost),
                ("$path", Truncate(path, 512)!),
                ("$status", status),
                ("$model", u.Model),
                ("$in", u.InputTokens),
                ("$out", u.OutputTokens),
                ("$cr", u.CacheReadTokens),
                ("$cw", u.CacheWriteTokens));
        }
    }

    /// <summary>The events of one run (or all, when null), oldest first.</summary>
    public IReadOnlyList<GatewayEvent> Read(long? runId = null)
    {
        using var connection = Storage.Db.OpenLog(connectionString);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT run_id, member, at, kind, guardrail, vhost, method, target, status, detail, count, bytes FROM gateway_events"
            + (runId is null ? "" : " WHERE run_id = $run") + " ORDER BY id;";
        if (runId is not null) cmd.Parameters.AddWithValue("$run", runId);
        using var reader = cmd.ExecuteReader();
        var list = new List<GatewayEvent>();
        while (reader.Read())
        {
            list.Add(new GatewayEvent(
                reader.LongOrNull(0),
                reader.StringOrNull(1),
                DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture),
                reader.GetString(3),
                reader.GetInt64(4) != 0,
                reader.StringOrNull(5),
                reader.StringOrNull(6),
                reader.StringOrNull(7),
                reader.IsDBNull(8) ? null : reader.GetInt32(8),
                reader.StringOrNull(9)) { Count = reader.GetInt32(10), Bytes = reader.LongOrNull(11) });
        }
        return list;
    }

    /// <summary>
    /// A team's Read the web requests grouped by host: how many and how many response bytes, the most bytes first
    /// (from <paramref name="since"/> when given). The team is the part of gateway_events.member before its '/'.
    /// </summary>
    public IReadOnlyList<ReadWebHostTotal> ReadWebHosts(string team, DateTimeOffset? since = null)
    {
        using var connection = Storage.Db.OpenLog(connectionString);
        return ReadWebHosts(connection.CreateCommand, team, since);
    }

    /// <inheritdoc cref="ReadWebHosts(string, DateTimeOffset?)"/>
    public static IReadOnlyList<ReadWebHostTotal> ReadWebHosts(Func<SqliteCommand> newCommand, string team, DateTimeOffset? since = null)
    {
        using var cmd = newCommand();
        cmd.CommandText = """
            SELECT vhost, SUM(count), COALESCE(SUM(bytes), 0) FROM gateway_events
            WHERE kind = $kind AND vhost IS NOT NULL AND lower(substr(member, 1, length($team) + 1)) = lower($team || '/')
            """ + (since is null ? "" : " AND at >= $since") + " GROUP BY lower(vhost) ORDER BY 3 DESC, 2 DESC, 1;";
        cmd.Parameters.AddWithValue("$kind", GatewayEventKinds.ReadWeb);
        cmd.Parameters.AddWithValue("$team", team);
        if (since is { } s) cmd.Parameters.AddWithValue("$since", s.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        using var reader = cmd.ExecuteReader();
        var list = new List<ReadWebHostTotal>();
        while (reader.Read()) list.Add(new ReadWebHostTotal(reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2)));
        return list;
    }

    /// <summary>
    /// Every run's Read the web requests from <paramref name="since"/>, one group per run and host (never a row per
    /// request): how many were read and refused, the bytes passed back, the first and last time. The Monitor's activity
    /// list shows each group as one line. Oldest group (by its last request) first; at most <paramref name="limit"/>, the newest.
    /// </summary>
    public static IReadOnlyList<ReadWebGroup> ReadWebGroups(Func<SqliteCommand> newCommand, DateTimeOffset since, int limit)
    {
        using var cmd = newCommand();
        cmd.CommandText = """
            SELECT run_id, member, lower(vhost),
                   SUM(CASE WHEN kind = $read THEN count ELSE 0 END), SUM(CASE WHEN kind = $denied THEN count ELSE 0 END),
                   COALESCE(SUM(bytes), 0), MIN(at), MAX(at), MAX(id)
            FROM gateway_events
            WHERE kind IN ($read, $denied) AND vhost IS NOT NULL AND run_id IS NOT NULL AND member IS NOT NULL AND at >= $since
            GROUP BY run_id, member, lower(vhost)
            ORDER BY MAX(id) DESC LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$read", GatewayEventKinds.ReadWeb);
        cmd.Parameters.AddWithValue("$denied", GatewayEventKinds.ReadWebDenied);
        cmd.Parameters.AddWithValue("$since", since.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 2000));
        using var reader = cmd.ExecuteReader();
        var list = new List<ReadWebGroup>();
        while (reader.Read())
            list.Add(new ReadWebGroup(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3), reader.GetInt64(4),
                reader.GetInt64(5), reader.GetString(6), reader.GetString(7)));
        list.Reverse();
        return list;
    }

    private static string? Truncate(string? s, int max) => s is null || s.Length <= max ? s : s[..max] + "…";
}
