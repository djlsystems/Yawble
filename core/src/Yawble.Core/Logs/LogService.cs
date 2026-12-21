using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Storage;

namespace Yawble.Core.Logs;

/// <summary>
/// What the Logs dialog asks for. <paramref name="Member"/> is "Team/Name". <paramref name="From"/> and
/// <paramref name="To"/> are ISO times (inclusive, compared as text). <paramref name="AsOf"/>: the time the first page
/// was read, so later pages are of the same list while new entries arrive. <paramref name="App"/>: only the rows about no
/// team and no member (the activity log's "app" rows); a source without such rows has none.
/// <paramref name="After"/>: the "after" a page gave, to read the page that follows it (newest first by time only; then
/// <paramref name="Offset"/> is only added to the answer's "next").
/// <paramref name="Part"/>: null the page and its total; <see cref="RowsOnly"/> the page, with a total only when it costs
/// nothing more (the page is the whole list); <see cref="TotalOnly"/> the total and no rows. A reader that wants the page
/// at once asks for the two apart.
/// <paramref name="Level"/> (a source with levels: All activity and the Diagnostics log): null or "default" every level but debug; "all"
/// every level; "error", "warning", "info" or "debug" that level only.
/// </summary>
public sealed record LogQuery(
    string Source, string? Team = null, string? Member = null, string? From = null, string? To = null, string? Text = null,
    IReadOnlyDictionary<string, string>? Filters = null, string? Sort = null, bool Descending = true, int Offset = 0,
    int Limit = 100, string? AsOf = null, bool App = false, string? Level = null, string? After = null, string? Part = null)
{
    public const string RowsOnly = "rows";
    public const string TotalOnly = "total";
}

/// <summary>
/// Where a page of a log read newest first ended: its last row's time and id. As text (the page's "after") it is given
/// back to read the page that follows.
/// </summary>
public sealed record LogCursor(string At, object Id)
{
    /// <summary>The cursor a page gave, or null for none; anything else is refused.</summary>
    public static LogCursor? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            if (JsonNode.Parse(text) is JsonArray { Count: 2 } pair && pair[0] is JsonValue at && at.TryGetValue<string>(out var time) && pair[1] is JsonValue id)
            {
                if (id.TryGetValue<long>(out var number)) return new LogCursor(time, number);
                if (id.TryGetValue<string>(out var name)) return new LogCursor(time, name);
            }
        }
        catch (System.Text.Json.JsonException) { }
        throw new ArgumentException("after is the \"after\" of the page before");
    }

    public override string ToString() => new JsonArray(At, Id is long number ? JsonValue.Create(number) : JsonValue.Create(Convert.ToString(Id, CultureInfo.InvariantCulture))).ToJsonString();
}

/// <summary>What a sweep did to give the space of its pruned rows back: nothing (a small prune), the free pages given back
/// now (auto_vacuum incremental), or the file's rewrite asked of the next start.</summary>
public enum ReclaimOutcome { None, Now, AtNextStart }

/// <summary>What pruning a source before a cutoff would delete.</summary>
public sealed record LogPrunePreview(string Source, string Title, string Cutoff, long Count, string? Oldest, string? Newest, string Loss, long Files);

/// <summary>
/// Every log the app keeps, for viewing and upkeep: the database logs (<see cref="LogSources"/>) and the log files
/// (<see cref="FileLogs"/>). Pages of entries, filtered, searched and sorted; what pruning would delete, and pruning it;
/// how long each log is kept, and the daily sweep that applies it.
/// </summary>
public sealed class LogService(string dataDir, string connectionString, TimeProvider? clock = null, Action<string>? log = null)
{
    public const int MaxPage = 200;
    public const string RetentionPrefix = "logs.retention.";
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public string DataDir => dataDir;

    /// <summary>Called with the id and title of each Concierge chat a retention prune deleted (set by the host to record them).</summary>
    public Action<string, string>? ChatsPruned { get; set; }

    /// <summary>Called with each statement <see cref="Query"/> is about to run on the database, for a test to read its plan.</summary>
    internal Action<SqliteCommand>? BeforeRead { get; set; }

    // ------------------------------------------------------------------ the sources

    public JsonArray Sources()
    {
        var list = new JsonArray();
        foreach (var s in LogSources.All)
        {
            list.Add(Describe(s.Id, s.Title, s.Group, s.About, s.Columns, s.Prune is not null, s.Prune?.Loss, s.KeptBecause, s.Prune?.DefaultDays,
                team: s.TeamWhere is not null, member: s.MemberWhere is not null, app: s.AppWhere is not null, levels: s.LevelSql is not null));
        }
        foreach (var f in FileLogs.All)
            list.Add(Describe(f.Id, f.Title, f.Group, f.About, f.Columns, true, f.Loss, null, f.DefaultDays, f.MemberInText, f.MemberInText, false, levels: f.Columns.Any(c => c.Key == "fields")));
        return list;
    }

    private JsonObject Describe(string id, string title, string group, string about, IReadOnlyList<LogColumn> columns, bool prunable,
        string? loss, string? kept, int? defaultDays, bool team, bool member, bool app, bool levels) => new()
    {
        ["id"] = id,
        ["title"] = title,
        ["group"] = group,
        ["about"] = about,
        ["columns"] = new JsonArray(columns.Select(c => (JsonNode)new JsonObject
        {
            ["key"] = c.Key, ["label"] = c.Label, ["kind"] = c.Kind, ["filter"] = c.Filter,
        }).ToArray()),
        ["prunable"] = prunable,
        ["loss"] = loss,
        ["keptBecause"] = kept,
        ["defaultDays"] = defaultDays,
        ["retentionDays"] = prunable ? RetentionDays(id, defaultDays) : null,
        ["team"] = team,
        ["member"] = member,
        // The source offers the app filter (logs.query app: true): the activity log's rows about no team and no member.
        ["app"] = app,
        // The source offers the Level filter (logs.query level) and its rows carry a level; debug is hidden by default.
        ["levels"] = levels,
    };

    private static bool Known(string id) => LogSources.Find(id) is not null || FileLogs.Find(id) is not null;

    // ------------------------------------------------------------------ reading

    /// <summary>
    /// A From or To bound as the UTC text the logs store ("O"), so the text comparison is a comparison of instants: a bound
    /// with a zone (Z or an offset, what the window sends for a local day) is converted to UTC; one without is read as UTC.
    /// A To given to less than a tick (milliseconds) reaches the end of that unit, so a day ending 23:59:59.999 keeps its
    /// last entries. Text that is not a time is left as given.
    /// </summary>
    internal static string? Bound(string? text, bool upper)
    {
        if (string.IsNullOrWhiteSpace(text)) return text;
        if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at)) return text;
        if (upper)
        {
            var dot = text.IndexOf('.');
            if (dot >= 0)
            {
                var digits = 0;
                while (dot + 1 + digits < text.Length && char.IsAsciiDigit(text[dot + 1 + digits])) digits++;
                if (digits is > 0 and < 7) at = at.AddTicks((long)Math.Pow(10, 7 - digits) - 1);
            }
        }
        return at.ToString("O", CultureInfo.InvariantCulture);
    }

    public JsonObject Query(LogQuery q)
    {
        q = q with { From = Bound(q.From, false), To = Bound(q.To, true) };
        var limit = Math.Clamp(q.Limit, 1, MaxPage);
        var offset = Math.Max(0, q.Offset);
        var asOf = q.AsOf ?? _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
        if (FileLogs.Find(q.Source) is { } file) return QueryFile(file, q, asOf, offset, limit);
        var s = LogSources.Find(q.Source) ?? throw new ArgumentException($"no log named '{q.Source}'");

        using var c = Open();
        using var cmd = c.CreateCommand();
        var where = Where(s, q, asOf, cmd, c);
        var sort = s.Columns.FirstOrDefault(col => col.Key == q.Sort) ?? s.Columns[0];
        var dir = q.Descending ? "DESC" : "ASC";
        var select = string.Join(", ", s.Columns.Select(col => $"{col.Sql} AS \"{col.Key}\""));
        // A source with levels also gives each row's level, after its columns.
        if (s.LevelSql is not null) select += $", {s.LevelSql} AS level";
        var head = $"SELECT {s.RowId} AS _id, {select} FROM {s.From} WHERE {where}";
        var sortIndex = 1 + s.Columns.ToList().IndexOf(sort);
        var limitParam = cmd.Parameters.AddWithValue("@limit", limit + 1);
        var rows = new JsonArray();
        var keys = new List<LogCursor>();

        // Reads the statement's rows onto the page, and each one's sort value and id as the database holds them.
        void Read()
        {
            BeforeRead?.Invoke(cmd);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var row = new JsonObject { ["_id"] = Value(r, 0)?.ToString() };
                for (var i = 0; i < s.Columns.Count; i++) row[s.Columns[i].Key] = Value(r, i + 1);
                if (s.LevelSql is not null) row["level"] = Value(r, s.Columns.Count + 1);
                rows.Add(LogRedaction.Row(row));
                keys.Add(new LogCursor(Convert.ToString(r.GetValue(sortIndex), CultureInfo.InvariantCulture) ?? "", r.GetValue(0)));
            }
        }

        // Newest first by time, the list's own order: a page starts after the last row of the one before (its time and
        // id, given back as "after"), so no row before it is read again. Any other order, and a later page asked for by
        // offset alone, skips the rows before it.
        var newestFirst = q.Descending && sort.Sql == s.Time;
        var after = newestFirst ? LogCursor.Parse(q.After) : null;
        if (q.Part == LogQuery.TotalOnly) return Page(rows, null, asOf, null).With(Count(cmd, s, where));
        if (newestFirst && (after is not null || offset == 0))
        {
            if (after is not null)
            {
                head += $" AND {s.Time} <= @afterAt AND ({s.Time} < @afterAt OR {s.RowId} < @afterId)";
                cmd.Parameters.AddWithValue("@afterAt", after.At);
                cmd.Parameters.AddWithValue("@afterId", after.Id);
            }
            var order = $" ORDER BY {s.Time} DESC, {s.RowId} DESC LIMIT @limit;";
            var from = cmd.Parameters.Add("@spanFrom", SqliteType.Text);
            var before = cmd.Parameters.Add("@spanBefore", SqliteType.Text);
            // One stretch of time after another, back from the newest, until the page is full: each statement's rows are
            // older than the last one's, so together they are the list in order.
            string? previous = null;
            foreach (var bound in SpanBounds(s, q, after?.At ?? asOf).Append(null))
            {
                cmd.CommandText = head + (bound is null ? "" : $" AND {s.Time} >= @spanFrom") + (previous is null ? "" : $" AND {s.Time} < @spanBefore") + order;
                from.Value = (object?)bound ?? DBNull.Value;
                before.Value = (object?)previous ?? DBNull.Value;
                limitParam.Value = limit + 1 - rows.Count;
                Read();
                if (rows.Count > limit) break;
                previous = bound;
            }
        }
        else
        {
            cmd.CommandText = head + $" ORDER BY {sort.Sql} {dir}, {s.RowId} {dir} LIMIT @limit OFFSET @offset;";
            limitParam.Value = limit + 1;
            cmd.Parameters.AddWithValue("@offset", offset);
            Read();
        }
        var more = rows.Count > limit;
        if (more) rows.RemoveAt(limit);

        var page = Page(rows, null, asOf, more ? offset + limit : null, more && newestFirst ? keys[limit - 1].ToString() : null);
        // The first page says how long the list is. A page that is not full is the whole list; a longer one is counted.
        if (offset == 0 && after is null)
        {
            if (!more) page["total"] = (long)rows.Count;
            else if (q.Part != LogQuery.RowsOnly) page.With(Count(cmd, s, where));
        }
        return page;
    }

    /// <summary>
    /// How many entries match, counted up to <see cref="CountCap"/>: past it the answer is "at least that many"
    /// (AtLeast), so a long log is not read to its end for a number.
    /// </summary>
    private (long? Total, long? AtLeast) Count(SqliteCommand cmd, LogSource s, string where)
    {
        cmd.CommandText = $"SELECT COUNT(*) FROM (SELECT 1 FROM {s.From} WHERE {where} LIMIT {CountCap + 1});";
        BeforeRead?.Invoke(cmd);
        var n = (long)cmd.ExecuteScalar()!;
        return n > CountCap ? (null, CountCap) : (n, null);
    }

    /// <summary>The most entries a page's total counts. A list longer than this says "at least this many" (totalAtLeast).</summary>
    public const int CountCap = 10_000;

    /// <summary>
    /// How far back from the newest entry each read of a source with <see cref="LogSource.ReadsInSpans"/> reaches, in
    /// turn: the last day, then the rest of the last week, and so on, then everything older. A stretch with a time bound
    /// at both ends reaches each table through its time index, so a page of recent entries costs the same however much
    /// older history the log holds.
    /// </summary>
    private static readonly TimeSpan[] Spans = [TimeSpan.FromDays(1), TimeSpan.FromDays(7), TimeSpan.FromDays(30), TimeSpan.FromDays(180)];

    /// <summary>
    /// The lower time bounds of the stretches a page is read in, newest first, counted back from <paramref name="newest"/>
    /// (the time the list is as of, the To filter if that is earlier, or the last row of the page before). None for a
    /// source read in one go, when the person set From (their own lower bound), or when the time does not parse.
    /// </summary>
    private static IEnumerable<string?> SpanBounds(LogSource s, LogQuery q, string newest)
    {
        if (!s.ReadsInSpans || !string.IsNullOrWhiteSpace(q.From)) return [];
        if (!string.IsNullOrWhiteSpace(q.To) && string.CompareOrdinal(q.To, newest) < 0) newest = q.To;
        if (!DateTimeOffset.TryParse(newest, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at)) return [];
        return Spans.Select(span => (string?)(at - span).ToString("O", CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// A page: its rows; total, the length of the whole list when the page says it (the first page), else null;
    /// totalAtLeast, set in place of total for a list longer than <see cref="CountCap"/>; asOf, the time the list is of;
    /// next, the offset of the page that follows, null at the end; after, what to give back as "after" to read that
    /// page from where this one ended (a list newest first by time), else null.
    /// </summary>
    private static JsonObject Page(JsonArray rows, long? total, string asOf, int? next, string? after = null) =>
        new() { ["rows"] = rows, ["total"] = total, ["totalAtLeast"] = null, ["asOf"] = asOf, ["next"] = next, ["after"] = after };

    /// <summary>The WHERE clause for a query, its parameters added to <paramref name="cmd"/>.</summary>
    private static string Where(LogSource s, LogQuery q, string asOf, SqliteCommand cmd, SqliteConnection c)
    {
        var parts = new List<string> { $"{s.Time} <= @asOf" };
        cmd.Parameters.AddWithValue("@asOf", asOf);
        var (team, teamId, member, name, memberId) = Identify(c, q.Team, q.Member);
        cmd.Parameters.AddWithValue("@team", (object?)team ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@teamId", (object?)teamId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@member", (object?)member ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@name", (object?)name ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@memberId", (object?)memberId ?? DBNull.Value);
        if (member is not null)
        {
            if (s.MemberWhere is null) parts.Add("0");
            else parts.Add($"({s.MemberWhere})");
        }
        else if (team is not null)
        {
            if (s.TeamWhere is null) parts.Add("0");
            else parts.Add($"({s.TeamWhere})");
        }
        if (q.App) parts.Add(s.AppWhere is null ? "0" : $"({s.AppWhere})");
        // Levels (a source with a level): debug is left out unless asked for ("debug" or "all"); a level picks that one.
        if (s.LevelSql is not null)
        {
            var wanted = q.Level?.Trim().ToLowerInvariant();
            if (wanted is null or "" or "default") parts.Add($"{s.LevelSql} <> '{LogLevels.Debug}'");
            else if (wanted != "all")
            {
                parts.Add($"{s.LevelSql} = @level");
                cmd.Parameters.AddWithValue("@level", LogLevels.Normal(wanted));
            }
        }
        if (!string.IsNullOrWhiteSpace(q.From)) { parts.Add($"{s.Time} >= @from"); cmd.Parameters.AddWithValue("@from", q.From); }
        if (!string.IsNullOrWhiteSpace(q.To)) { parts.Add($"{s.Time} <= @to"); cmd.Parameters.AddWithValue("@to", q.To); }
        var n = 0;
        foreach (var (key, value) in q.Filters ?? new Dictionary<string, string>())
        {
            var col = s.Columns.FirstOrDefault(x => x.Key == key && x.Filter);
            if (col is null) continue;
            parts.Add($"COALESCE(CAST({col.Sql} AS TEXT), '') = @f{n}");
            cmd.Parameters.AddWithValue($"@f{n}", value);
            n++;
        }
        if (!string.IsNullOrWhiteSpace(q.Text))
        {
            parts.Add("(" + string.Join(" OR ", s.Columns.Select(col => $"CAST({col.Sql} AS TEXT) LIKE @q ESCAPE '\\'")) + ")");
            cmd.Parameters.AddWithValue("@q", "%" + Escape(q.Text.Trim()) + "%");
        }
        return string.Join(" AND ", parts);
    }

    /// <summary>A team name, and a member "Team/Name", resolved to what the sources' predicates use.</summary>
    private static (string? Team, long? TeamId, string? Member, string? Name, long? MemberId) Identify(SqliteConnection c, string? team, string? member)
    {
        string? name = null;
        if (!string.IsNullOrWhiteSpace(member))
        {
            var slash = member.IndexOf('/');
            if (slash <= 0) throw new ArgumentException("member is \"Team/Name\"");
            team = member[..slash];
            name = member[(slash + 1)..];
        }
        else member = null;
        if (string.IsNullOrWhiteSpace(team)) return (null, null, null, null, null);
        long? teamId = null, memberId = null;
        using var cmd = c.Command("SELECT id FROM teams WHERE name = @t COLLATE NOCASE;", ("@t", team));
        if (cmd.ExecuteScalar() is long t) teamId = t;
        if (name is not null && teamId is not null)
        {
            cmd.CommandText = "SELECT id FROM members WHERE team_id = @id AND name = @n COLLATE NOCASE;";
            cmd.Parameters.AddWithValue("@id", teamId);
            cmd.Parameters.AddWithValue("@n", name);
            if (cmd.ExecuteScalar() is long m) memberId = m;
        }
        return (team, teamId, member, name, memberId);
    }

    /// <summary>The values a filter column has (most used first, at most 200), within the team or member chosen.</summary>
    public JsonArray Values(string source, string column, string? team = null, string? member = null, bool app = false)
    {
        if (FileLogs.Find(source) is { } file)
        {
            var index = file.Columns.ToList().FindIndex(c => c.Key == column && c.Filter);
            if (index < 0) throw new ArgumentException($"'{column}' is not a filter of {source}");
            return new JsonArray(file.Read(dataDir).Select(e => e.Fields[index] ?? "").Where(v => v.Length > 0)
                .GroupBy(v => v).OrderByDescending(g => g.Count()).Take(200).Select(g => (JsonNode)g.Key).ToArray());
        }
        var s = LogSources.Find(source) ?? throw new ArgumentException($"no log named '{source}'");
        var col = s.Columns.FirstOrDefault(x => x.Key == column && x.Filter) ?? throw new ArgumentException($"'{column}' is not a filter of {source}");
        using var c = Open();
        using var cmd = c.CreateCommand();
        var where = Where(s, new LogQuery(source, team, member, App: app), _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture), cmd, c);
        cmd.CommandText = $"SELECT CAST({col.Sql} AS TEXT) AS v, COUNT(*) AS n FROM {s.From} WHERE {where} GROUP BY v HAVING v IS NOT NULL AND v <> '' ORDER BY n DESC, v LIMIT 200;";
        var list = new JsonArray();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    /// <summary>
    /// The level of a file log's entry: a structured Diagnostics line's own (its fields column), else read from its text;
    /// a log without a fields column has no levels (null).
    /// </summary>
    private static string? LevelOf(FileLogSource f, string[] e, int fieldsIndex, int textIndex)
    {
        if (fieldsIndex < 0) return null;
        if (e[fieldsIndex] is { Length: > 0 } column && DiagFields.Get(DiagFields.Parse(column), DiagFields.LevelKey) is { } level)
            return LogLevels.Normal(level);
        return LogLevels.Of(null, textIndex >= 0 ? e[textIndex] : null);
    }

    /// <summary>
    /// Whether an entry is about <paramref name="team"/> (and <paramref name="name"/>, when given): a structured line by
    /// its team and member fields only; an untagged (older) line by naming them in its text.
    /// </summary>
    private static bool AboutWho(string[] e, int fieldsIndex, string team, string? name)
    {
        if (fieldsIndex >= 0 && e[fieldsIndex] is { Length: > 0 } column)
        {
            var (t, m) = DiagFields.TeamMember(DiagFields.Parse(column));
            if (!string.Equals(t, team, StringComparison.OrdinalIgnoreCase)) return false;
            return name is null || string.Equals(m, name, StringComparison.OrdinalIgnoreCase);
        }
        // A member by its name and its team both named ("Alpha/Ines", "team Alpha: Ines ..."): its bare name would match a
        // namesake in another team.
        bool Says(string s) => e.Any(v => v?.Contains(s, StringComparison.OrdinalIgnoreCase) == true);
        return Says(team) && (name is null || Says(name));
    }

    private JsonObject QueryFile(FileLogSource f, LogQuery q, string asOf, int offset, int limit)
    {
        var cols = f.Columns.ToList();
        var fieldsIndex = cols.FindIndex(c => c.Key == "fields");
        var textIndex = cols.FindIndex(c => c.Key == "text");
        IEnumerable<string[]> rows = f.Read(dataDir).Select(e => e.Fields).Where(e => string.CompareOrdinal(e[0] ?? "", asOf) <= 0);
        if (q.App) rows = [];
        // Levels (a log with a fields column): debug is left out unless asked for ("debug" or "all"); a level picks that one.
        if (fieldsIndex >= 0)
        {
            var wanted = q.Level?.Trim().ToLowerInvariant();
            rows = wanted switch
            {
                null or "" or "default" => rows.Where(e => LevelOf(f, e, fieldsIndex, textIndex) != LogLevels.Debug),
                "all" => rows,
                _ => rows.Where(e => LevelOf(f, e, fieldsIndex, textIndex) == LogLevels.Normal(wanted)),
            };
        }
        if (!string.IsNullOrWhiteSpace(q.Member))
        {
            var slash = q.Member.IndexOf('/');
            var (team, name) = (q.Member[..Math.Max(0, slash)], q.Member[(slash + 1)..]);
            rows = f.MemberInText ? rows.Where(e => AboutWho(e, fieldsIndex, team, name)) : [];
        }
        else if (!string.IsNullOrWhiteSpace(q.Team))
            rows = f.MemberInText ? rows.Where(e => AboutWho(e, fieldsIndex, q.Team.Trim(), null)) : [];
        if (!string.IsNullOrWhiteSpace(q.From)) rows = rows.Where(e => string.CompareOrdinal(e[0] ?? "", q.From) >= 0);
        if (!string.IsNullOrWhiteSpace(q.To)) rows = rows.Where(e => string.CompareOrdinal(e[0] ?? "", q.To) <= 0);
        foreach (var (key, value) in q.Filters ?? new Dictionary<string, string>())
        {
            var i = f.Columns.ToList().FindIndex(c => c.Key == key && c.Filter);
            if (i >= 0) rows = rows.Where(e => (e[i] ?? "") == value);
        }
        if (!string.IsNullOrWhiteSpace(q.Text))
        {
            var text = q.Text.Trim();
            rows = rows.Where(e => e.Any(v => v?.Contains(text, StringComparison.OrdinalIgnoreCase) == true));
        }
        var sortIndex = Math.Max(0, f.Columns.ToList().FindIndex(c => c.Key == q.Sort));
        var list = rows.ToList();
        list.Sort((a, b) => string.CompareOrdinal(a[sortIndex] ?? "", b[sortIndex] ?? ""));
        if (q.Descending) list.Reverse();
        var page = new JsonArray();
        if (q.Part == LogQuery.TotalOnly) return Page(page, list.Count, asOf, null);
        foreach (var (e, i) in list.Skip(offset).Take(limit).Select((e, i) => (e, i)))
        {
            var row = new JsonObject { ["_id"] = $"{offset + i}" };
            for (var k = 0; k < f.Columns.Count; k++) row[f.Columns[k].Key] = e[k];
            if (fieldsIndex >= 0) row["level"] = LevelOf(f, e, fieldsIndex, textIndex);
            page.Add(LogRedaction.Row(row));
        }
        return Page(page, offset == 0 ? list.Count : null, asOf, offset + limit < list.Count ? offset + limit : null);
    }

    /// <summary>
    /// logs.tail's read of the activity log: its entries at or after <paramref name="since"/> (ISO), oldest first, at
    /// most <paramref name="limit"/>, model usage left out (no token counts leave this way). Each with its row id.
    /// </summary>
    public IReadOnlyList<(string Id, LogTailEntry Entry)> TailSince(string since, int limit = 500)
    {
        var s = LogSources.Find(LogSources.Activity)!;
        using var c = Open();
        using var cmd = c.Command($"SELECT t.rid, t.at, t.source, t.member, t.event, t.details FROM {s.From} WHERE t.at >= @since AND t.source <> 'Model usage' ORDER BY t.at, t.rid LIMIT @limit;",
            ("@since", since), ("@limit", limit));
        var list = new List<(string, LogTailEntry)>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            string? Str(int i) => r.IsDBNull(i) ? null : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture);
            var source = Str(2) ?? "";
            var key = Str(3);
            // "Team/Name", "Team/<Team>" (about a team) or "/app" (about the app: no team, member "app").
            var slash = key?.IndexOf('/') ?? -1;
            var (team, member) = slash >= 0 ? (slash > 0 ? key![..slash] : null, key![(slash + 1)..]) : ((string?)null, (string?)null);
            var ev = Str(4);
            var text = Str(5);
            var message = source == "Messages";
            var level = LogLevels.OfActivity(source, ev, text);
            list.Add((Str(0) ?? "", new LogTailEntry(Str(1) ?? "", source, level, team, member, ev, text, message && LogLevels.IsDeliverableEvent(ev))));
        }
        return list;
    }

    /// <summary>The teams and their members ("Team/Name"), archived ones too, for the team and member filters.</summary>
    public JsonObject Who()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT t.name, m.name FROM teams t LEFT JOIN members m ON m.team_id = t.id ORDER BY t.name COLLATE NOCASE, CASE m.role WHEN 'manager' THEN 0 ELSE 1 END, m.name COLLATE NOCASE;";
        var teams = new JsonArray();
        var members = new JsonArray();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var team = r.GetString(0);
            if (seen.Add(team)) teams.Add(team);
            if (!r.IsDBNull(1)) members.Add(new JsonObject { ["team"] = team, ["name"] = r.GetString(1), ["key"] = $"{team}/{r.GetString(1)}" });
        }
        return new JsonObject { ["teams"] = teams, ["members"] = members };
    }

    // ------------------------------------------------------------------ pruning

    /// <summary>What pruning <paramref name="source"/> before <paramref name="cutoff"/> (ISO) would delete.</summary>
    public LogPrunePreview PrunePreview(string source, string cutoff)
    {
        if (FileLogs.Find(source) is { } f)
        {
            var old = f.Read(dataDir).Select(e => e.Fields[0] ?? "").Where(t => string.CompareOrdinal(t, cutoff) < 0).Order(StringComparer.Ordinal).ToList();
            return new(f.Id, f.Title, cutoff, old.Count, old.FirstOrDefault(), old.LastOrDefault(), f.Loss, 0);
        }
        var s = LogSources.Find(source) ?? throw new ArgumentException($"no log named '{source}'");
        var p = s.Prune ?? throw new ArgumentException($"{s.Title} is kept: {s.KeptBecause}");
        var quietSince = QuietSince();
        using var c = Open();
        // A source that prepares its decision writes temp tables: in a transaction that is rolled back, so a preview
        // changes nothing.
        using var tx = c.BeginTransaction(deferred: true);
        if (p.Prepare is not null) c.Exec(tx, p.Prepare, ("@cutoff", cutoff), ("@quietSince", quietSince));
        long count = 0, files = 0;
        string? oldest = null, newest = null;
        foreach (var t in p.Tables)
        {
            using var cmd = c.Command(tx, $"SELECT COUNT(*), MIN({t.TimeColumn}), MAX({t.TimeColumn}) {(t.FileColumn is null ? "" : $", COUNT({t.FileColumn})")} FROM {t.Table} WHERE {PruneWhere(t)};",
                ("@cutoff", cutoff), ("@quietSince", quietSince));
            using var r = cmd.ExecuteReader();
            r.Read();
            count += r.GetInt64(0);
            if (!r.IsDBNull(1) && (oldest is null || string.CompareOrdinal(r.GetString(1), oldest) < 0)) oldest = r.GetString(1);
            if (!r.IsDBNull(2) && (newest is null || string.CompareOrdinal(r.GetString(2), newest) > 0)) newest = r.GetString(2);
            if (t.FileColumn is not null) files += r.GetInt64(3);
        }
        tx.Rollback();
        return new(s.Id, s.Title, cutoff, count, oldest, newest, p.Loss, files);
    }

    /// <summary>Answers newer than this are kept whatever the cutoff: a network denial and a tool's Not now hold the agent off
    /// for <see cref="LogSources.AnswerQuiet"/>, and pruning them would lift it.</summary>
    private string QuietSince() => (_clock.GetUtcNow() - LogSources.AnswerQuiet).ToString("O", CultureInfo.InvariantCulture);

    private static string PruneWhere(LogPrune p) => $"{p.TimeColumn} < @cutoff" + (p.Where is null ? "" : $" AND ({p.Where})");

    /// <summary>How many rows one delete statement of a prune takes.</summary>
    public const int PruneChunk = 5000;

    /// <summary>
    /// Deletes the entries of <paramref name="source"/> before <paramref name="cutoff"/>; how many went. A source's
    /// tables are pruned in one transaction, so a log that reads several tables loses its old entries from all of them
    /// or from none. Each table is deleted <see cref="PruneChunk"/> rows at a time, so no single statement holds a
    /// year of rows. Foreign keys are checked at the commit, not after each chunk: a chunk may take a row before the rows
    /// that point at it, which a later chunk takes.
    /// </summary>
    public long Prune(string source, string cutoff)
    {
        if (FileLogs.Find(source) is { } f) return f.Prune(dataDir, cutoff);
        var s = LogSources.Find(source) ?? throw new ArgumentException($"no log named '{source}'");
        var p = s.Prune ?? throw new ArgumentException($"{s.Title} is kept: {s.KeptBecause}");
        var quietSince = QuietSince();
        using var c = Open();
        using var tx = c.BeginTransaction();
        c.Exec(tx, "PRAGMA defer_foreign_keys = ON;");
        if (p.Prepare is not null) c.Exec(tx, p.Prepare, ("@cutoff", cutoff), ("@quietSince", quietSince));
        // The chats this prune deletes, read before they go: each is recorded once the prune is committed.
        var prunedChats = new List<(string Id, string Title)>();
        if (s.Id == "concierge" && ChatsPruned is not null)
        {
            using var chats = c.Command(tx, "SELECT c.id, c.title FROM concierge_conversations c WHERE c.id IN (SELECT id FROM temp.pruned_conversations);");
            using var cr = chats.ExecuteReader();
            while (cr.Read()) prunedChats.Add((cr.GetString(0), cr.IsDBNull(1) ? "" : cr.GetString(1)));
        }
        var lifted = Lift(c, tx, p.Lift);
        long deleted = 0;
        var folders = new List<string>();
        foreach (var t in p.Tables)
        {
            if (t.FolderColumn is not null)
            {
                using var named = c.Command(tx, $"SELECT {t.FolderColumn} FROM {t.Table} WHERE {PruneWhere(t)} AND {t.FolderColumn} IS NOT NULL;",
                    ("@cutoff", cutoff), ("@quietSince", quietSince));
                using var r = named.ExecuteReader();
                while (r.Read()) folders.Add(r.GetString(0));
            }
            if (t.FileColumn is not null)
            {
                using var files = c.Command(tx, $"SELECT {t.FileColumn} FROM {t.Table} WHERE {PruneWhere(t)} AND {t.FileColumn} IS NOT NULL;",
                    ("@cutoff", cutoff), ("@quietSince", quietSince));
                using var r = files.ExecuteReader();
                while (r.Read()) DeleteFile(r.GetString(0));
            }
            using var cmd = c.Command(tx, $"DELETE FROM {t.Table} WHERE {t.Key} IN (SELECT {t.Key} FROM {t.Table} WHERE {PruneWhere(t)} LIMIT {PruneChunk});",
                ("@cutoff", cutoff), ("@quietSince", quietSince));
            int n;
            do
            {
                n = cmd.ExecuteNonQuery();
                deleted += n;
            } while (n > 0);
        }
        foreach (var sql in lifted) c.Exec(tx, sql);
        tx.Commit();
        foreach (var (id, title) in prunedChats) ChatsPruned?.Invoke(id, title);
        // The rows are gone: their folders go after them, so a prune that fails keeps both.
        foreach (var folder in folders) DeleteFolder(folder);
        if (p.Tables.Any(t => t.Table == "backlog_items")) SweepBacklogFiles(c);
        return deleted;
    }

    /// <summary>
    /// A prune deletes archived backlog items in SQL: the files attached to them (backlog/&lt;label&gt;/ in the data folder)
    /// go after them, with those of any item deleted before that left its folder behind. A failure is logged; the prune stands.
    /// </summary>
    private void SweepBacklogFiles(SqliteConnection c)
    {
        try
        {
            var items = new HashSet<long>();
            long newest;
            using (var tx = c.BeginTransaction(deferred: true))
            {
                using (var seq = c.Command(tx, "SELECT coalesce((SELECT seq FROM sqlite_sequence WHERE name = 'backlog_items'), 0);"))
                    newest = Convert.ToInt64(seq.ExecuteScalar(), CultureInfo.InvariantCulture);
                using var cmd = c.Command(tx, "SELECT id FROM backlog_items;");
                using var r = cmd.ExecuteReader();
                while (r.Read()) items.Add(r.GetInt64(0));
            }
            Board.BacklogFiles.Sweep(dataDir, items, newest, log);
        }
        catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"Logs: the files of pruned backlog items were not removed: {e.Message}");
        }
    }

    /// <summary>
    /// Deletes a folder under the app's root (the parent of its data folder) given by its path relative to the root, with
    /// '/' between names. Nothing on the way down to it, nor the folder itself, may be a link or junction: then it stays. A
    /// link inside it is removed, never followed. Nothing is deleted when the data folder has no app root above it.
    /// </summary>
    private void DeleteFolder(string relative)
    {
        if (Bus.BusHost.AppRootFor(dataDir) is not { } root) return;
        var parts = relative.Split('/');
        if (parts.Length < 2 || parts.Any(n => n.Length == 0 || n is "." or ".." || n.IndexOfAny([':', '\\', '\0']) >= 0)) return;
        var folder = Path.Combine([root, .. parts]);
        try
        {
            if (!Directory.Exists(folder) || Ops.PathLinks.FirstLink(root, Path.Combine(parts)) is not null) return;
            foreach (var f in Ops.FolderWalk.Files(folder))
                if (f.Attributes.HasFlag(FileAttributes.ReadOnly)) f.Attributes &= ~FileAttributes.ReadOnly;
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"Logs: the folder {folder} was not deleted: {e.Message}");
        }
    }

    /// <summary>
    /// Drops each of <paramref name="triggers"/> in <paramref name="tx"/> and returns the statements that make them again,
    /// read from the schema as they are, for the caller to run before it commits. A trigger the schema lacks is skipped.
    /// </summary>
    private static List<string> Lift(SqliteConnection c, SqliteTransaction tx, IReadOnlyList<string>? triggers)
    {
        var again = new List<string>();
        foreach (var name in triggers ?? [])
        {
            if (c.Scalar(tx, "SELECT sql FROM sqlite_master WHERE type = 'trigger' AND name = @n;", ("@n", name)) is not string sql) continue;
            c.Exec(tx, $"DROP TRIGGER \"{name}\";");
            again.Add(sql + ";");
        }
        return again;
    }

    /// <summary>Deletes a file the app wrote under its data folder; nothing outside it.</summary>
    private void DeleteFile(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var root = Path.GetFullPath(dataDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!full.StartsWith(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return;
            File.Delete(full);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (ArgumentException) { }
    }

    // ------------------------------------------------------------------ retention

    /// <summary>How many days <paramref name="source"/> is kept; 0 is forever.</summary>
    public int RetentionDays(string source)
    {
        var d = LogSources.Find(source)?.Prune?.DefaultDays ?? FileLogs.Find(source)?.DefaultDays;
        return RetentionDays(source, d);
    }

    private int RetentionDays(string source, int? defaultDays)
    {
        using var c = Open();
        var stored = c.Scalar("SELECT value FROM app_meta WHERE key = @k;", ("@k", RetentionPrefix + source));
        return stored is string v && int.TryParse(v, CultureInfo.InvariantCulture, out var days) ? days : defaultDays ?? 0;
    }

    /// <summary>Keeps <paramref name="source"/> for <paramref name="days"/> days (0: forever; at least 1 otherwise).</summary>
    public void SetRetention(string source, int days)
    {
        if (!Known(source)) throw new ArgumentException($"no log named '{source}'");
        if (LogSources.Find(source) is { Prune: null } kept) throw new ArgumentException($"{kept.Title} is kept: {kept.KeptBecause}");
        if (days < 0 || days > 3650) throw new ArgumentException("days is 0 (keep forever) to 3650");
        using var c = Open();
        c.Exec("INSERT INTO app_meta (key, value) VALUES (@k, @v) ON CONFLICT(key) DO UPDATE SET value = @v;",
            ("@k", RetentionPrefix + source), ("@v", days.ToString(CultureInfo.InvariantCulture)));
    }

    /// <summary>The cutoff for keeping <paramref name="days"/> days, as of now.</summary>
    public string CutoffFor(int days) => (_clock.GetUtcNow() - TimeSpan.FromDays(days)).ToString("O", CultureInfo.InvariantCulture);

    /// <summary>
    /// Applies every retention: each prunable log loses what is older than its days. Also forgets transcripts whose
    /// file is gone. Returns how many entries went, by source.
    /// </summary>
    public IReadOnlyDictionary<string, long> Sweep() => SweepUntil(CancellationToken.None);

    /// <summary><see cref="Sweep"/>, whose giving back of space stops between two steps when <paramref name="ct"/> ends.</summary>
    private IReadOnlyDictionary<string, long> SweepUntil(CancellationToken ct)
    {
        try { new Transcripts.TranscriptStore(dataDir, connectionString, _clock).RecoverAbandoned(log); }
        catch (SqliteException e) { log?.Invoke($"Transcript recovery failed: {e.Message}"); }
        var done = new Dictionary<string, long>();
        long rows = 0;
        foreach (var id in LogSources.All.Where(s => s.Prune is not null).Select(s => s.Id).Concat(FileLogs.All.Select(f => f.Id)))
        {
            var days = RetentionDays(id);
            if (days <= 0) continue;
            try
            {
                var n = Prune(id, CutoffFor(days));
                if (n > 0) done[id] = n;
                if (LogSources.Find(id) is not null) rows += n;
            }
            catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException)
            {
                log?.Invoke($"Logs: keeping {id} to {days} days failed: {e.Message}");
            }
        }
        var orphans = ForgetMissingTranscripts();
        if (orphans > 0) done["transcripts"] = done.GetValueOrDefault("transcripts") + orphans;
        rows += orphans;
        // One line per sweep, at debug (routine).
        if (done.Count > 0)
            Diag.Debug("logs", "Logs: pruned " + string.Join(", ", done.Select(d => $"{d.Value} {d.Key} entr{(d.Value == 1 ? "y" : "ies")}")) + " past their retention",
                [.. done.Select(d => (d.Key, (object?)d.Value))]);
        // Every prune has committed: the space its rows held is given back outside any of their transactions.
        LastReclaim = Reclaim(rows, ct);
        return done;
    }

    // ------------------------------------------------------------------ giving the space back

    /// <summary>A sweep that deletes at least this many database rows gives their space back.</summary>
    public const long ReclaimRows = 10_000;

    /// <summary>A sweep after which at least this share of the file's pages is free also gives it back, when that is at
    /// least <see cref="ReclaimMinPages"/> pages (a small file's few free pages are not worth it).</summary>
    public const double ReclaimFreeShare = 0.10;

    /// <summary>The fewest free pages a sweep gives back by share alone (40 MB at the usual 4 KB page).</summary>
    public const long ReclaimMinPages = 10_240;

    /// <summary>
    /// How many free pages one step of an incremental vacuum gives back. Each step is its own short write transaction, so a
    /// bus write waits for one step at most (far inside its 5-second busy wait), never for the whole file.
    /// </summary>
    public const int ReclaimStepPages = 2048;

    /// <summary>What the last <see cref="Sweep"/> did to give space back.</summary>
    public ReclaimOutcome LastReclaim { get; private set; } = ReclaimOutcome.None;

    /// <summary>
    /// Gives back the space of a large prune (<paramref name="rows"/> deleted, or <see cref="ReclaimFreeShare"/> of the file
    /// free): with auto_vacuum incremental, the free pages go now, <see cref="ReclaimStepPages"/> at a time, between which the
    /// bus writes as usual; otherwise a full VACUUM would hold the database's write lock for the whole rewrite (the bus would
    /// wait past its busy timeout and fail its writes), and on Windows the file another connection maps cannot be cut, so the
    /// rewrite is asked of the next start (<see cref="Storage.DbCompaction"/>, before anything else connects), which also
    /// makes the file incremental from then on. Never throws; never runs inside a prune's transaction.
    /// </summary>
    private ReclaimOutcome Reclaim(long rows, CancellationToken ct)
    {
        try
        {
            using var c = Open();
            var pages = c.ScalarLong("PRAGMA page_count;");
            var free = c.ScalarLong("PRAGMA freelist_count;");
            if (free <= 0) return ReclaimOutcome.None;
            if (rows < ReclaimRows && (free < ReclaimMinPages || free < pages * ReclaimFreeShare)) return ReclaimOutcome.None;
            if (c.ScalarLong("PRAGMA auto_vacuum;") != 2)
            {
                c.Exec("INSERT INTO app_meta (key, value) VALUES (@k, @v) ON CONFLICT(key) DO UPDATE SET value = @v;",
                    ("@k", Storage.DbCompaction.RequestedKey), ("@v", _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture)));
                Diag.Info("logs", $"Logs: {rows} rows pruned, {free} of {pages} pages free; the database file is made smaller at the next start",
                    [("rows", rows), ("free", free), ("pages", pages)]);
                return ReclaimOutcome.AtNextStart;
            }
            var before = free;
            while (free > 0 && !ct.IsCancellationRequested)
            {
                c.Exec($"PRAGMA incremental_vacuum({ReclaimStepPages});");
                var left = c.ScalarLong("PRAGMA freelist_count;");
                if (left >= free) break; // no progress: leave the rest for the next sweep
                free = left;
            }
            // The shorter file reaches the disk at a checkpoint: one now that waits for no reader or writer.
            c.Exec("PRAGMA wal_checkpoint(PASSIVE);");
            Diag.Info("logs", $"Logs: {rows} rows pruned; {before - free} free pages given back",
                [("rows", rows), ("reclaimed", before - free), ("pages", pages)]);
            return ReclaimOutcome.Now;
        }
        catch (SqliteException e)
        {
            log?.Invoke($"Logs: giving back the space of pruned rows failed: {e.Message}");
            return ReclaimOutcome.None;
        }
    }

    /// <summary>Removes the rows of finished transcripts whose file no longer exists.</summary>
    public int ForgetMissingTranscripts()
    {
        using var c = Open();
        var gone = new List<long>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT run_id, path FROM transcripts WHERE ended_at IS NOT NULL;";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                if (r.IsDBNull(1) || !File.Exists(r.GetString(1))) gone.Add(r.GetInt64(0));
        }
        if (gone.Count == 0) return 0;
        // One commit for all of them, a few hundred ids per statement.
        using var tx = c.BeginTransaction();
        foreach (var ids in gone.Chunk(500))
        {
            c.Exec(tx, $"DELETE FROM transcripts WHERE run_id IN ({string.Join(", ", ids.Select(id => id.ToString(CultureInfo.InvariantCulture)))});");
        }
        tx.Commit();
        return gone.Count;
    }

    /// <summary>
    /// Sweeps now, then once a day, until <paramref name="ct"/> ends. After each sweep the query planner's statistics
    /// are refreshed, so its plans follow the tables as they grow and shrink.
    /// </summary>
    public async Task RunDailyAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { SweepUntil(ct); }
            catch (Exception e) when (e is SqliteException or IOException) { log?.Invoke($"Logs: the daily sweep failed: {e.Message}"); }
            Storage.Db.Optimize(connectionString, log);
            try { await Task.Delay(TimeSpan.FromDays(1), _clock, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    // ------------------------------------------------------------------ helpers

    private SqliteConnection Open()
    {
        var c = Storage.Db.OpenLog(connectionString);
        LogSources.AddFunctions(c);
        return c;
    }

    private static JsonNode? Value(SqliteDataReader r, int i)
    {
        if (r.IsDBNull(i)) return null;
        return r.GetValue(i) switch
        {
            long l => JsonValue.Create(l),
            double d => JsonValue.Create(d),
            string s => JsonValue.Create(s),
            byte[] => null,
            var o => JsonValue.Create(Convert.ToString(o, CultureInfo.InvariantCulture)),
        };
    }

    private static string Escape(string text) => text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
}

/// <summary>Sets a page's count.</summary>
file static class PageCount
{
    public static JsonObject With(this JsonObject page, (long? Total, long? AtLeast) count)
    {
        page["total"] = count.Total;
        page["totalAtLeast"] = count.AtLeast;
        return page;
    }
}
