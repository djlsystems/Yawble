using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Ipc;
using Yawble.Core.Logs;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Logs;

/// <summary>
/// How a log is read a page at a time, over a real migrated database: newest first, a page starts after the last row of
/// the one before (its "after"), with entries of the same time kept apart by their id; the All activity log reads one
/// stretch of time after another, each table through its time index, and still reaches its oldest entries; a long
/// list's total is counted up to a cap; the page and its total can be asked for apart. Every row is made up here.
/// </summary>
public sealed class LogPagingTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 13, 12, 0, 0, TimeSpan.Zero);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly TempDb _db = new();
    private readonly LogService _logs;

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    public LogPagingTests()
    {
        _logs = new LogService(_db.Dir, _db.ConnectionString, new Clock(Now));
        Exec("INSERT INTO teams (id, name, created_at) VALUES (1, 'web', @t);", ("@t", Ago(900)));
        Exec("INSERT INTO members (id, team_id, name, role, cli, instructions, created_at) VALUES (11, 1, 'DeveloperAda', 'member', 'claude', '', @t);", ("@t", Ago(900)));
    }

    public void Dispose() => _db.Dispose();

    private static string Ago(double days) => (Now - TimeSpan.FromDays(days)).ToString("O");

    private void Exec(string sql, params (string, object?)[] args)
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (k, v) in args) cmd.Parameters.AddWithValue(k, v ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    private static List<JsonObject> Rows(JsonObject page) => page["rows"]!.AsArray().Select(r => r!.AsObject()).ToList();

    private static string Id(JsonObject row) => row["_id"]!.GetValue<string>();

    /// <summary>Entries in every stretch of time the activity log is read in, and older than all of them; some share a time.</summary>
    private void SeedActivityAcrossAYearAndMore()
    {
        foreach (var days in new[] { 0.1, 0.1, 0.5, 3, 3, 6.9, 20, 20, 100, 179, 400, 400, 800 })
        {
            Exec("INSERT INTO audit_log (at, via, user_name, method, target, outcome) VALUES (@a, 'app', 'pat', 'teams.pause', 'teamId=1', 'done');", ("@a", Ago(days)));
            Exec("INSERT INTO gateway_events (run_id, member, at, kind, method, target, status) VALUES (1, 'web/DeveloperAda', @a, 'forward', 'POST', '/v1/messages', 200);", ("@a", Ago(days)));
            Exec("INSERT INTO usage_events (at, run_key, member, vhost, path, status, model, input_tokens, output_tokens) VALUES (@a, 'r-1', 'web/DeveloperAda', 'model.yawble.internal', '/v1/messages', 200, 'opus', 1, 1);", ("@a", Ago(days)));
        }
        Exec("INSERT INTO run_records (run_key, team, member, cli, kind, backend, end_class, exit_code, duration_ms, started_at, ended_at) VALUES ('r-1', 'web', 'DeveloperAda', 'claude', 'headless', 'wxc', 'completed', 0, 1000, @a, @b), ('r-2', 'web', 'DeveloperAda', 'claude', 'headless', 'wxc', NULL, NULL, NULL, @c, NULL);",
            ("@a", Ago(500)), ("@b", Ago(0.2)), ("@c", Ago(50)));
    }

    /// <summary>Every page of a list, each asked for with the "after" of the one before.</summary>
    private List<JsonObject> PagesByAfter(LogQuery q)
    {
        var all = new List<JsonObject>();
        var page = _logs.Query(q);
        while (true)
        {
            all.AddRange(Rows(page));
            if (page["next"] is null) { Assert.Null(page["after"]); return all; }
            page = _logs.Query(q with { Offset = page["next"]!.GetValue<int>(), AsOf = page["asOf"]!.GetValue<string>(), After = page["after"]!.GetValue<string>() });
        }
    }

    /// <summary>Every page of a list, each asked for by its offset alone.</summary>
    private List<JsonObject> PagesByOffset(LogQuery q)
    {
        var all = new List<JsonObject>();
        var page = _logs.Query(q);
        while (true)
        {
            all.AddRange(Rows(page));
            if (page["next"] is null) return all;
            page = _logs.Query(q with { Offset = page["next"]!.GetValue<int>(), AsOf = page["asOf"]!.GetValue<string>() });
        }
    }

    [Fact]
    public void NewestFirst_APageStartsAfterTheLastRowOfTheOneBefore_EntriesOfOneTimeIncluded()
    {
        // Seven audit entries, five of them at the same time: a page boundary falls among them.
        foreach (var days in new[] { 1.0, 2, 2, 2, 2, 2, 3 })
            Exec("INSERT INTO audit_log (at, via, method, outcome) VALUES (@a, 'app', 'teams.pause', 'done');", ("@a", Ago(days)));

        var first = _logs.Query(new LogQuery("audit", Limit: 3));
        Assert.Equal(3, first["next"]!.GetValue<int>());
        var last = Rows(first)[2];
        Assert.Equal(new JsonArray(last["at"]!.GetValue<string>(), long.Parse(Id(last))).ToJsonString(), first["after"]!.GetValue<string>());

        var byAfter = PagesByAfter(new LogQuery("audit", Limit: 3)).Select(Id).ToList();
        Assert.Equal(["1", "6", "5", "4", "3", "2", "7"], byAfter);
        Assert.Equal(PagesByOffset(new LogQuery("audit", Limit: 3)).Select(Id), byAfter);
    }

    [Fact]
    public void AnEntryWrittenAfterTheFirstPage_IsNotInTheLaterOnes()
    {
        foreach (var days in new[] { 1.0, 2, 3, 4 })
            Exec("INSERT INTO audit_log (at, via, method, outcome) VALUES (@a, 'app', 'teams.pause', 'done');", ("@a", Ago(days)));
        var first = _logs.Query(new LogQuery("audit", Limit: 2));
        // Dated between the first page's two rows, and after the list's time: it belongs to neither page.
        Exec("INSERT INTO audit_log (at, via, method, outcome) VALUES (@a, 'app', 'teams.resume', 'done');", ("@a", Now.AddMinutes(1).ToString("O")));
        var second = _logs.Query(new LogQuery("audit", Limit: 2, Offset: 2, AsOf: first["asOf"]!.GetValue<string>(), After: first["after"]!.GetValue<string>()));
        Assert.Equal(["3", "4"], Rows(second).Select(Id));
        Assert.Null(second["next"]);
        Assert.Null(second["after"]);
        Assert.Null(second["total"]);
    }

    [Fact]
    public void AllActivity_PagedByAfter_IsTheWholeListInOrder_BackToItsOldestEntry()
    {
        SeedActivityAcrossAYearAndMore();
        var q = new LogQuery(LogSources.Activity, Limit: 4, Level: "all");

        var byAfter = PagesByAfter(q);
        // 13 times of 3 entries each, the audit entry twice over (about the team; none about the app), and two runs.
        Assert.Equal(13 * 3 + 2, byAfter.Count);
        Assert.Equal(byAfter.Select(Id).Distinct(), byAfter.Select(Id));
        var keys = byAfter.Select(r => (At: r["at"]!.GetValue<string>(), Id: Id(r))).ToList();
        Assert.Equal(keys.OrderByDescending(k => k.At, StringComparer.Ordinal).ThenByDescending(k => k.Id, StringComparer.Ordinal), keys);
        Assert.Equal(Ago(800), keys[^1].At);
        // The same list as one read by offsets, and as one page of everything.
        Assert.Equal(PagesByOffset(q).Select(Id), byAfter.Select(Id));
        Assert.Equal(Rows(_logs.Query(q with { Limit = 200 })).Select(Id), byAfter.Select(Id));
    }

    [Fact]
    public void AllActivity_WithFilters_IsStillTheWholeList()
    {
        SeedActivityAcrossAYearAndMore();
        var usage = new LogQuery(LogSources.Activity, Limit: 5, Level: "all", Filters: new Dictionary<string, string> { ["source"] = "Model usage" });
        Assert.Equal(13, PagesByAfter(usage).Count);
        // To: the stretches count back from it. From: the person's own bound.
        Assert.Equal(4, PagesByAfter(usage with { To = Ago(150) }).Count);
        Assert.Equal(5, PagesByAfter(usage with { From = Ago(5) }).Count);
        // A member: its network and usage entries and its runs; the audit entries are about the team.
        Assert.Equal(13 * 2 + 2, PagesByAfter(new LogQuery(LogSources.Activity, Limit: 7, Level: "all", Member: "web/DeveloperAda")).Count);
    }

    /// <summary>The plan of each statement a query runs: its lines, per statement.</summary>
    private List<(string Sql, List<string> Plan)> Plans(LogQuery q)
    {
        var plans = new List<(string, List<string>)>();
        _logs.BeforeRead = cmd =>
        {
            using var explain = cmd.Connection!.CreateCommand();
            explain.CommandText = "EXPLAIN QUERY PLAN " + cmd.CommandText;
            foreach (SqliteParameter p in cmd.Parameters) explain.Parameters.AddWithValue(p.ParameterName, p.Value ?? DBNull.Value);
            var lines = new List<string>();
            using var r = explain.ExecuteReader();
            while (r.Read()) lines.Add(r.GetString(3));
            plans.Add((cmd.CommandText, lines));
        };
        try { _logs.Query(q); }
        finally { _logs.BeforeRead = null; }
        return plans;
    }

    [Fact]
    public void AllActivity_ReadsAStretchOfTime_EachTableThroughItsTimeIndex()
    {
        SeedActivityAcrossAYearAndMore();
        // A full first page: the newest stretch (the last day) holds more than the page.
        var plans = Plans(new LogQuery(LogSources.Activity, Limit: 2, Level: "all", Part: LogQuery.RowsOnly));

        var (sql, plan) = Assert.Single(plans);
        Assert.Contains("t.at >= @spanFrom", sql);
        // No table is read whole: the only scan is of the gathered rows themselves (t).
        Assert.Equal(["SCAN t"], plan.Where(l => l.StartsWith("SCAN", StringComparison.Ordinal)));
        foreach (var index in new[]
                 {
                     "ix_run_records_at", "ix_gateway_events_at", "ix_integration_calls_at", "ix_integration_asks_at", "ix_network_asks_at",
                     "ix_tool_ask_events_at", "ix_usage_events_at", "ix_messages_occurred", "ix_transcripts_started", "ix_agent_changes_at", "ix_audit_log_at",
                 })
            Assert.Contains(plan, l => l.Contains($"USING INDEX {index} (", StringComparison.Ordinal) && l.Contains(">?", StringComparison.Ordinal));
    }

    [Fact]
    public void AllActivity_APageFromAfter_AlsoReadsAStretchOfTime()
    {
        SeedActivityAcrossAYearAndMore();
        var first = _logs.Query(new LogQuery(LogSources.Activity, Limit: 2, Level: "all"));
        var plans = Plans(new LogQuery(LogSources.Activity, Limit: 2, Level: "all", Offset: 2, AsOf: first["asOf"]!.GetValue<string>(), After: first["after"]!.GetValue<string>()));

        var (sql, plan) = Assert.Single(plans);
        Assert.Contains("t.at >= @spanFrom", sql);
        Assert.Equal(["SCAN t"], plan.Where(l => l.StartsWith("SCAN", StringComparison.Ordinal)));
    }

    [Fact]
    public void ALogOfOneTable_ReadsAPageFromAfter_ThroughItsTimeIndex_WithoutSorting()
    {
        foreach (var days in new[] { 1.0, 2, 3, 4 })
            Exec("INSERT INTO audit_log (at, via, method, outcome) VALUES (@a, 'app', 'teams.pause', 'done');", ("@a", Ago(days)));
        var first = _logs.Query(new LogQuery("audit", Limit: 2));
        var plans = Plans(new LogQuery("audit", Limit: 2, Offset: 2, AsOf: first["asOf"]!.GetValue<string>(), After: first["after"]!.GetValue<string>()));

        var (sql, plan) = Assert.Single(plans);
        Assert.DoesNotContain("OFFSET", sql);
        Assert.Contains(plan, l => l.Contains("USING INDEX ix_audit_log_at", StringComparison.Ordinal));
        Assert.DoesNotContain(plan, l => l.Contains("TEMP B-TREE", StringComparison.Ordinal));
    }

    [Fact]
    public void AnotherOrder_IsPagedByOffset_AndGivesNoAfter()
    {
        foreach (var days in new[] { 1.0, 2, 3 })
            Exec("INSERT INTO audit_log (at, via, method, outcome) VALUES (@a, 'app', 'teams.pause', 'done');", ("@a", Ago(days)));
        var oldestFirst = _logs.Query(new LogQuery("audit", Limit: 2, Descending: false));
        Assert.Equal(["3", "2"], Rows(oldestFirst).Select(Id));
        Assert.Equal(2, oldestFirst["next"]!.GetValue<int>());
        Assert.Null(oldestFirst["after"]);
        Assert.Equal(["1"], Rows(_logs.Query(new LogQuery("audit", Limit: 2, Descending: false, Offset: 2))).Select(Id));
        Assert.Null(_logs.Query(new LogQuery("audit", Limit: 2, Sort: "method"))["after"]);
    }

    [Fact]
    public void ALongList_IsCountedUpToTheCap_AndAShorterOneExactly()
    {
        // One more than the cap, and three of another kind among them.
        Exec($"WITH RECURSIVE s(x) AS (SELECT 0 UNION ALL SELECT x + 1 FROM s WHERE x < {LogService.CountCap}) INSERT INTO audit_log (at, via, method, outcome) SELECT @a, 'app', CASE WHEN x < 3 THEN 'teams.resume' ELSE 'teams.pause' END, 'done' FROM s;",
            ("@a", Ago(1)));

        var all = _logs.Query(new LogQuery("audit", Limit: 2));
        Assert.Null(all["total"]);
        Assert.Equal(LogService.CountCap, all["totalAtLeast"]!.GetValue<long>());

        var few = _logs.Query(new LogQuery("audit", Limit: 2, Filters: new Dictionary<string, string> { ["method"] = "teams.resume" }));
        Assert.Equal(3, few["total"]!.GetValue<long>());
        Assert.Null(few["totalAtLeast"]);

        // Exactly the cap is still a number.
        Exec("DELETE FROM audit_log WHERE id = (SELECT MAX(id) FROM audit_log);");
        var atCap = _logs.Query(new LogQuery("audit", Limit: 2));
        Assert.Equal(LogService.CountCap, atCap["total"]!.GetValue<long>());
        Assert.Null(atCap["totalAtLeast"]);
    }

    [Fact]
    public void APageThatIsTheWholeList_SaysItsTotalWithoutCounting()
    {
        foreach (var days in new[] { 1.0, 2, 3 })
            Exec("INSERT INTO audit_log (at, via, method, outcome) VALUES (@a, 'app', 'teams.pause', 'done');", ("@a", Ago(days)));

        var plans = Plans(new LogQuery("audit"));
        Assert.DoesNotContain(plans, p => p.Sql.Contains("COUNT(", StringComparison.Ordinal));
        Assert.Equal(3, _logs.Query(new LogQuery("audit"))["total"]!.GetValue<long>());
        // A full page is counted.
        Assert.Contains(Plans(new LogQuery("audit", Limit: 2)), p => p.Sql.Contains("COUNT(", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ThePageAndItsTotal_CanBeAskedForApart()
    {
        foreach (var days in new[] { 1.0, 2, 3 })
            Exec("INSERT INTO audit_log (at, via, method, outcome) VALUES (@a, 'app', 'teams.pause', 'done');", ("@a", Ago(days)));
        var rpc = new LogRpc(_logs);
        JsonObject Params(string? part, int limit) => new() { ["source"] = "audit", ["limit"] = limit, ["part"] = part };

        var rows = (JsonObject)(await rpc.DispatchAsync("logs.query", Params("rows", 2), Ct))!;
        Assert.Equal(2, Rows(rows).Count);
        Assert.Null(rows["total"]);
        Assert.Null(rows["totalAtLeast"]);
        Assert.Equal(2, rows["next"]!.GetValue<int>());
        Assert.DoesNotContain(Plans(new LogQuery("audit", Limit: 2, Part: LogQuery.RowsOnly)), p => p.Sql.Contains("COUNT(", StringComparison.Ordinal));

        var total = (JsonObject)(await rpc.DispatchAsync("logs.query", Params("total", 2), Ct))!;
        Assert.Empty(Rows(total));
        Assert.Equal(3, total["total"]!.GetValue<long>());
        Assert.Null(total["next"]);

        // The page alone still says its total when it is the whole list.
        Assert.Equal(3, ((JsonObject)(await rpc.DispatchAsync("logs.query", Params("rows", 5), Ct))!)["total"]!.GetValue<long>());
        // A log file answers the same way.
        Assert.Empty(Rows(_logs.Query(new LogQuery("diagnostics", Part: LogQuery.TotalOnly))));

        Assert.Equal("bad_params", (await Assert.ThrowsAsync<RpcException>(() => rpc.DispatchAsync("logs.query", Params("some", 2), Ct))).Code);
    }

    [Fact]
    public async Task AnAfterThatNoPageGave_IsRefused()
    {
        var rpc = new LogRpc(_logs);
        foreach (var bad in new[] { "nonsense", "[]", "[1, 2]", "{\"at\":\"x\"}", "[\"2026-11-13\"]" })
            Assert.Equal("bad_params", (await Assert.ThrowsAsync<RpcException>(() =>
                rpc.DispatchAsync("logs.query", new JsonObject { ["source"] = "audit", ["after"] = bad }, Ct))).Code);
    }
}
