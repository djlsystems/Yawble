using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Ipc;
using Yawble.Core.Link;
using Yawble.Core.Logs;
using Yawble.Core.Provenance;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Logs;

/// <summary>
/// The Logs dialog's service over a real migrated database: every source reads, filters, searches, sorts and pages; a
/// member's activity gathers every log about it; pruning says what it deletes and deletes only that; retention is kept
/// per source and swept. Every row is made up here.
/// </summary>
public sealed class LogServiceTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 13, 12, 0, 0, TimeSpan.Zero);
    private readonly TempDb _db = new();
    private readonly Clock _clock = new(Now);

    /// <summary>A clock the test moves by hand.</summary>
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }
    private readonly LogService _logs;

    public LogServiceTests()
    {
        _logs = new LogService(_db.Dir, _db.ConnectionString, _clock);
        Seed();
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

    private string Transcript(string member, long run)
    {
        var path = Path.Combine(_db.Dir, "transcripts", member.Replace('/', Path.DirectorySeparatorChar), $"run-{run}.log");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "output");
        return path;
    }

    private void Seed()
    {
        Exec("INSERT INTO teams (id, name, created_at) VALUES (1, 'web', @t), (2, 'docs', @t);", ("@t", Ago(400)));
        Exec("INSERT INTO members (id, team_id, name, role, cli, instructions, created_at) VALUES (10, 1, 'Manager', 'manager', 'claude', '', @t), (11, 1, 'DeveloperAda', 'member', 'claude', '', @t), (12, 2, 'Manager', 'manager', 'codex', '', @t);", ("@t", Ago(400)));
        // Audit: one about Ada by id, one about her by name, one about the team only, and an old one.
        Exec("INSERT INTO audit_log (at, via, user_name, method, target, outcome) VALUES (@a, 'app', 'pat', 'members.saveSettings', 'memberId=11', 'done'), (@b, 'cloud', 'viewer@example.com', 'teams.setEnv', 'team=web member=DeveloperAda', 'done'), (@c, 'app', 'pat', 'teams.pause', 'teamId=1', 'done'), (@d, 'app', 'pat', 'teams.pause', 'teamId=2', 'done');",
            ("@a", Ago(1)), ("@b", Ago(2)), ("@c", Ago(3)), ("@d", Ago(500)));
        Exec("INSERT INTO gateway_events (run_id, member, at, kind, method, target, status, detail) VALUES (1, 'web/DeveloperAda', @a, 'connect-denied', 'CONNECT', 'evil.example:443', 403, 'not an allowed host'), (1, 'web/DeveloperAda', @b, 'forward', 'POST', '/v1/messages', 200, NULL), (2, 'docs/Manager', @c, 'forward', 'POST', '/v1/messages', 200, NULL);",
            ("@a", Ago(1)), ("@b", Ago(400)), ("@c", Ago(1)));
        Exec("INSERT INTO run_records (run_key, team, member, cli, kind, backend, end_class, exit_code, duration_ms, started_at, ended_at) VALUES ('r-1', 'web', 'DeveloperAda', 'claude', 'headless', 'wxc', 'completed', 0, 61000, @a, @a), ('r-2', 'docs', 'Manager', 'codex', 'headless', 'wxc', 'failed', 1, 1000, @b, @b);",
            ("@a", Ago(1)), ("@b", Ago(2)));
        Exec("INSERT INTO integration_calls (at, integration, team, member, args, decision, rule) VALUES (@a, 'gh', 'web', 'web/DeveloperAda', '[\"pr\",\"list\"]', 'allow', 'preset');", ("@a", Ago(1)));
        Exec("INSERT INTO integration_asks (at, integration, team_id, member, args, reason, deliverable, causation_seq, state, decided_by, decided_at) VALUES (@a, 'az', 1, 'web/DeveloperAda', '[\"login\"]', 'deploy', 1, 1, 'approved', 'pat', @a), (@b, 'az', 1, 'web/DeveloperAda', '[\"group\"]', 'old but waiting', 1, 1, 'pending', NULL, NULL);",
            ("@a", Ago(1)), ("@b", Ago(600)));
        Exec("INSERT INTO usage_events (at, run_key, member, vhost, path, status, model, input_tokens, output_tokens) VALUES (@a, 'r-1', 'web/DeveloperAda', 'model.yawble.internal', '/v1/messages', 200, 'opus', 1200, 300);", ("@a", Ago(1)));
        Exec("INSERT INTO messages (type, payload, source, depth, occurred_at, via) VALUES ('agent.instruction.web/DeveloperAda', '{\"text\":\"add the login page\"}', 'web/Manager', 0, @a, 'agent'), ('agent.handback', '{\"delivered\":\"login page on members/developerada\"}', 'web/DeveloperAda', 0, @b, 'agent'), ('agent.instruction.docs/Manager', '{\"text\":\"write the guide\"}', 'person', 0, @c, 'app');",
            ("@a", Ago(1.5)), ("@b", Ago(1.2)), ("@c", Ago(1)));
        Exec("INSERT INTO agent_changes (at, kind, subject, from_agent, to_agent, from_model, to_model, effective_model, actor_via, actor_user, how) VALUES (@a, 'member-agent', 'member:web/DeveloperAda', 'claude', 'codex', '', '', '', 'app', 'pat', 'settings');", ("@a", Ago(3)));
        var recent = Transcript("web/DeveloperAda", 1);
        var old = Transcript("web/DeveloperAda", 2);
        Exec("INSERT INTO transcripts (run_id, member, path, started_at, ended_at, bytes) VALUES (1, 'web/DeveloperAda', @p1, @a, @a, 6), (2, 'web/DeveloperAda', @p2, @b, @b, 6), (3, 'web/DeveloperAda', @p3, @a, @a, 6);",
            ("@p1", recent), ("@p2", old), ("@p3", Path.Combine(_db.Dir, "transcripts", "gone.log")), ("@a", Ago(1)), ("@b", Ago(40)));
    }

    private JsonObject Q(LogQuery q) => _logs.Query(q);

    private static List<JsonObject> Rows(JsonObject page) => page["rows"]!.AsArray().Select(r => r!.AsObject()).ToList();

    [Fact]
    public void EverySourceAnswers_WithAndWithoutATeamOrMember()
    {
        foreach (var s in _logs.Sources().Select(x => x!["id"]!.GetValue<string>()))
        {
            Assert.NotNull(Q(new LogQuery(s))["rows"]);
            Assert.NotNull(Q(new LogQuery(s, Team: "web"))["rows"]);
            Assert.NotNull(Q(new LogQuery(s, Member: "web/DeveloperAda", Text: "a"))["rows"]);
        }
    }

    [Fact]
    public void AMembersActivity_GathersEveryLogAboutIt_AndNothingElse()
    {
        var page = Q(new LogQuery(LogSources.Activity, Member: "web/DeveloperAda", Limit: 200));
        var rows = Rows(page);
        Assert.All(rows, r => Assert.Equal("DeveloperAda", r["member"]!.GetValue<string>()));
        var sources = rows.Select(r => r["source"]!.GetValue<string>()).ToHashSet();
        Assert.Equal(["Agent changes", "Approvals", "Audit", "Messages", "Model usage", "Network", "Runs", "Tool calls", "Transcripts"], sources.Order());
        // Both audit entries about her: by id and by name; never the team-only one.
        Assert.Equal(2, rows.Count(r => r["source"]!.GetValue<string>() == "Audit"));
        // What she was told, and what she handed back.
        Assert.Contains(rows, r => r["event"]!.GetValue<string>() == "instruction from web/Manager");
        Assert.Contains(rows, r => r["event"]!.GetValue<string>() == "agent.handback");
        Assert.Equal(rows.Count, page["total"]!.GetValue<long>());
        // Newest first by default.
        var times = rows.Select(r => r["at"]!.GetValue<string>()).ToList();
        Assert.Equal(times.OrderDescending(StringComparer.Ordinal), times);
    }

    /// <summary>A tool call's row keeps "web/DeveloperAda" as written; renamed by hand, the team still finds it in All activity, by its id.</summary>
    [Fact]
    public void AfterTheTeamIsRenamedByHand_AllActivity_StillFindsItsToolCalls_UnderTheNewName()
    {
        Exec("UPDATE teams SET name = 'frontend' WHERE id = 1;");
        var toolCalls = new Dictionary<string, string> { ["source"] = "Tool calls" };

        var byTeam = Assert.Single(Rows(Q(new LogQuery(LogSources.Activity, Team: "frontend", Filters: toolCalls))));
        Assert.Equal("gh allow", byTeam["event"]!.GetValue<string>());
        Assert.Equal("frontend", byTeam["team"]!.GetValue<string>());
        Assert.Equal("DeveloperAda", byTeam["member"]!.GetValue<string>());
        Assert.Single(Rows(Q(new LogQuery(LogSources.Activity, Member: "frontend/DeveloperAda", Filters: toolCalls))));

        // the old name is no team now: it finds none of them
        Assert.Empty(Rows(Q(new LogQuery(LogSources.Activity, Team: "web", Filters: toolCalls))));
        // a row no team is linked to still shows as written
        Exec("INSERT INTO integration_calls (at, integration, team, member, args, decision) VALUES (@a, 'gh', 'gone', 'gone/Bo', '[]', 'allow');", ("@a", Ago(1)));
        Assert.Equal("Bo", Assert.Single(Rows(Q(new LogQuery(LogSources.Activity, Member: "gone/Bo", Filters: toolCalls))))["member"]!.GetValue<string>());
    }

    [Fact]
    public void TheManagersActivity_IncludesTheInstructionsItSent()
    {
        var rows = Rows(Q(new LogQuery(LogSources.Activity, Member: "web/Manager")));
        Assert.Contains(rows, r => r["event"]!.GetValue<string>() == "instruction to web/DeveloperAda");
    }

    [Fact]
    public void FiltersSearchAndSort()
    {
        var denied = Rows(Q(new LogQuery("gateway", Filters: new Dictionary<string, string> { ["kind"] = "connect-denied" })));
        Assert.Equal("evil.example:443", Assert.Single(denied)["target"]!.GetValue<string>());

        Assert.Single(Rows(Q(new LogQuery("audit", Text: "VIEWER@example"))));
        Assert.Empty(Rows(Q(new LogQuery("audit", Text: "100%_"))));

        var asc = Rows(Q(new LogQuery("runs", Sort: "duration", Descending: false)));
        Assert.Equal(["docs", "web"], asc.Select(r => r["team"]!.GetValue<string>()));
        Assert.Equal(61.0, asc[1]["duration"]!.GetValue<double>());

        Assert.Equal(["web"], Rows(Q(new LogQuery("runs", Team: "web"))).Select(r => r["team"]!.GetValue<string>()));
        // The audit entries that name the team: by name with a member, and by id.
        Assert.Equal(2, Rows(Q(new LogQuery("audit", Team: "web"))).Count);

        var since = Rows(Q(new LogQuery("audit", From: Ago(2.5))));
        Assert.Equal(2, since.Count);
    }

    [Fact]
    public void TheDayFilter_IsALocalDayGivenAsInstants()
    {
        // 22:00 on 11 Nov at UTC-5 is already the 12th in UTC; the last tick of the local day and the first of the next.
        Exec("INSERT INTO audit_log (at, via, method, outcome) VALUES (@a, 'app', 'late', 'done'), (@b, 'app', 'lastTick', 'done'), (@c, 'app', 'nextDay', 'done');",
            ("@a", "2026-11-12T03:00:00.0000000+00:00"), ("@b", "2026-11-12T04:59:59.9999999+00:00"), ("@c", "2026-11-12T05:00:00.0000000+00:00"));
        string[] Methods(string from, string to) => Rows(Q(new LogQuery("audit", From: from, To: to))).Select(r => r["method"]!.GetValue<string>()).Order().ToArray();

        // The window sends the local midnights as UTC instants (UTC-5), the end of the day to the millisecond.
        Assert.Equal(new[] { "late", "lastTick", "teams.setEnv" }.Order(), Methods("2026-11-11T05:00:00.000Z", "2026-11-12T04:59:59.999Z"));
        // The same day with an offset instead of Z.
        Assert.Equal(new[] { "late", "lastTick", "teams.setEnv" }.Order(), Methods("2026-11-11T00:00:00-05:00", "2026-11-11T23:59:59.999-05:00"));
        // A zoneless bound is still read as UTC.
        Assert.Equal(new[] { "teams.pause", "teams.setEnv" }.Order(), Methods("2026-11-10T00:00:00", "2026-11-11T23:59:59.9999999"));
    }

    [Fact]
    public void TheBoundOfADayFilter_IsUtcText_AndAToReachesTheEndOfItsPrecision()
    {
        Assert.Equal("2026-11-11T05:00:00.0000000+00:00", LogService.Bound("2026-11-11T00:00:00-05:00", false));
        Assert.Equal("2026-11-12T04:59:59.9999999+00:00", LogService.Bound("2026-11-12T04:59:59.999Z", true));
        Assert.Equal("2026-11-12T04:59:59.9990000+00:00", LogService.Bound("2026-11-12T04:59:59.999Z", false));
        Assert.Null(LogService.Bound(null, true));
        Assert.Equal("not a time", LogService.Bound("not a time", true));
    }

    [Fact]
    public void PagesFollowOneSnapshot_AndSayWhereTheNextStarts()
    {
        var first = Q(new LogQuery("audit", Limit: 2));
        Assert.Equal(4, first["total"]!.GetValue<long>());
        Assert.Equal(2, first["next"]!.GetValue<int>());
        // An entry written after the first page is not in the later pages of that list.
        Exec("INSERT INTO audit_log (at, via, method, outcome) VALUES (@a, 'app', 'teams.resume', 'done');", ("@a", Now.AddMinutes(1).ToString("O")));
        var second = Q(new LogQuery("audit", Limit: 2, Offset: 2, AsOf: first["asOf"]!.GetValue<string>()));
        Assert.Equal(2, Rows(second).Count);
        Assert.Null(second["next"]);
        Assert.Null(second["total"]);
        var ids = Rows(first).Concat(Rows(second)).Select(r => r["_id"]!.GetValue<string>()).ToList();
        Assert.Equal(ids.Distinct(), ids);
    }

    [Fact]
    public void FilterValues_AreTheOnesInTheLog()
    {
        Assert.Equal(["forward", "connect-denied"], _logs.Values("gateway", "kind").Select(v => v!.GetValue<string>()));
        Assert.Equal(["connect-denied", "forward"], _logs.Values("gateway", "kind", member: "web/DeveloperAda").Select(v => v!.GetValue<string>()).Order());
        Assert.Throws<ArgumentException>(() => _logs.Values("gateway", "detail"));
    }

    [Fact]
    public void PruningSaysWhatGoes_ThenDeletesOnlyThat()
    {
        var cutoff = _logs.CutoffFor(365);
        var preview = _logs.PrunePreview("audit", cutoff);
        Assert.Equal(1, preview.Count);
        Assert.Equal(Ago(500), preview.Oldest);
        Assert.Contains("who changed what", preview.Loss);
        Assert.Equal(1, _logs.Prune("audit", cutoff));
        Assert.Equal(3, Q(new LogQuery("audit"))["total"]!.GetValue<long>());

        // A request still waiting for an answer is never pruned, however old.
        Assert.Equal(0, _logs.PrunePreview("approvals", "9999-12-31").Count - 1);
        _logs.Prune("approvals", "9999-12-31");
        Assert.Equal("pending", Assert.Single(Rows(Q(new LogQuery("approvals"))))["state"]!.GetValue<string>());

        // All activity is read from the other logs: it has nothing of its own to prune.
        Assert.Throws<ArgumentException>(() => _logs.PrunePreview(LogSources.Activity, cutoff));
        Assert.Throws<ArgumentException>(() => _logs.Prune(LogSources.Activity, cutoff));
    }

    [Fact]
    public void PruningApprovals_AlsoPrunesAnsweredNetworkAsks_NeverAWaitingOne()
    {
        Exec("""
            INSERT INTO network_asks (at, team_id, member, host, method, last_seen, state, scope, decided_by, decided_at) VALUES
              (@old, 1, 'web/DeveloperAda', 'pypi.org', 'CONNECT', @old, 'allowed', 'everywhere', 'pat', @old),
              (@old, 1, 'web/DeveloperAda', 'evil.example', 'CONNECT', @old, 'denied', NULL, 'pat', @old),
              (@older, 1, 'web/DeveloperAda', 'npmjs.org', 'CONNECT', @older, 'pending', NULL, NULL, NULL),
              (@new, 1, 'web/DeveloperAda', 'nuget.org', 'CONNECT', @new, 'allowed', 'agent', 'pat', @new);
            """, ("@old", Ago(400)), ("@older", Ago(700)), ("@new", Ago(1)));
        int NetworkRows(string? state = null)
        {
            using var c = new SqliteConnection(_db.ConnectionString);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT count(*) FROM network_asks" + (state is null ? ";" : " WHERE state = @s;");
            if (state is not null) cmd.Parameters.AddWithValue("@s", state);
            return Convert.ToInt32(cmd.ExecuteScalar());
        }

        // The preview counts the two answered network asks older than a year (the seeded tool-call asks are recent or waiting).
        var preview = _logs.PrunePreview("approvals", _logs.CutoffFor(365));
        Assert.Equal(2, preview.Count);
        Assert.Equal(Ago(400), preview.Oldest);

        // The sweep keeps the Approvals log to 365 days: both go, the 700-day-old waiting ask and the recent one stay.
        Assert.Equal(2, _logs.Sweep()["approvals"]);
        Assert.Equal(2, NetworkRows());
        Assert.Equal(1, NetworkRows("pending"));

        // A year later the recent answers (network and tool call) go too; the waiting asks never do.
        _clock.Advance(TimeSpan.FromDays(365));
        Assert.Equal(2, _logs.Sweep()["approvals"]);
        Assert.Equal(1, NetworkRows());
        Assert.Equal(1, NetworkRows("pending"));
        Assert.All(Rows(Q(new LogQuery("approvals"))), r => Assert.Equal("pending", r["state"]!.GetValue<string>()));
    }

    private long Count(string sql)
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private long ToolAsk(string tool, string state, string at, string? decidedAt, params (string Kind, string At)[] events)
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO tool_asks (at, team_id, tool, member, last_seen, state, decided_by, decided_at)
            VALUES (@at, 1, @tool, 'web/DeveloperAda', @at, @state, @by, @decided) RETURNING id;
            """;
        cmd.Parameters.AddWithValue("@at", at);
        cmd.Parameters.AddWithValue("@tool", tool);
        cmd.Parameters.AddWithValue("@state", state);
        cmd.Parameters.AddWithValue("@by", decidedAt is null ? DBNull.Value : "pat");
        cmd.Parameters.AddWithValue("@decided", (object?)decidedAt ?? DBNull.Value);
        var id = (long)cmd.ExecuteScalar()!;
        foreach (var (kind, when) in events)
            Exec("INSERT INTO tool_ask_events (ask_id, at, kind) VALUES (@a, @at, @k);", ("@a", id), ("@at", when), ("@k", kind));
        return id;
    }

    [Fact]
    public void PruningApprovals_AlsoPrunesAnsweredToolAsks_KeepsWaitingOnesAndThe24HourQuiets()
    {
        static string HoursAgo(double h) => (Now - TimeSpan.FromHours(h)).ToString("O");
        var installed = ToolAsk("git", "installed", Ago(401), Ago(400), ("asked", Ago(401)), ("install", Ago(400)), ("installed", Ago(400)));
        ToolAsk("node-lts", "pending", Ago(700), null, ("asked", Ago(700)));
        ToolAsk("python-3", "installing", Ago(500), null, ("asked", Ago(500)), ("install", Ago(500)));
        // Not now for the same package under each of its two names, both within the 24 hours.
        ToolAsk("dotnet-sdk-10", "dismissed", HoursAgo(20), HoursAgo(12), ("asked", HoursAgo(20)), ("not now", HoursAgo(12)));
        ToolAsk("dotnet-sdk-lts", "dismissed", HoursAgo(10), HoursAgo(6), ("asked", HoursAgo(10)), ("not now", HoursAgo(6)));
        // A Not now whose 24 hours are over.
        ToolAsk("gh", "dismissed", Ago(3), Ago(2), ("asked", Ago(3)), ("not now", Ago(2)));
        Exec("""
            INSERT INTO network_asks (at, team_id, member, host, method, last_seen, state, decided_by, decided_at) VALUES
              (@recent, 1, 'web/DeveloperAda', 'quiet.example', 'CONNECT', @recent, 'denied', 'pat', @recent),
              (@older, 1, 'web/DeveloperAda', 'over.example', 'CONNECT', @older, 'denied', 'pat', @older);
            """, ("@recent", HoursAgo(12)), ("@older", Ago(2)));
        var seededAnswered = Count("SELECT count(*) FROM integration_asks WHERE state <> 'pending'");

        // Keeping a year: only the ask installed 400 days ago goes, with its three events; the preview says so.
        var preview = _logs.PrunePreview("approvals", _logs.CutoffFor(365));
        Assert.Equal(4, preview.Count);
        Assert.Equal(4, _logs.Prune("approvals", _logs.CutoffFor(365)));
        Assert.Equal(0, Count($"SELECT count(*) FROM tool_asks WHERE id = {installed}"));
        Assert.Equal(0, Count($"SELECT count(*) FROM tool_ask_events WHERE ask_id = {installed}"));

        // Pruning all of it: the answered tool-call asks, the denial older than 24 hours and the old Not now (with its two
        // events) go. The preview's count is what is deleted.
        preview = _logs.PrunePreview("approvals", "9999-12-31");
        Assert.Equal(seededAnswered + 1 + 1 + 2, preview.Count);
        Assert.Equal(preview.Count, _logs.Prune("approvals", "9999-12-31"));
        Assert.Equal(["dotnet-sdk-10", "dotnet-sdk-lts", "node-lts", "python-3"],
            Rows(Q(new LogQuery("approvals"))).Where(r => r["integration"]!.GetValue<string>() == "host tool")
                .Select(r => r["args"]!.GetValue<string>().Split(':')[0]).Distinct().Order());
        Assert.Equal(4, Count("SELECT count(*) FROM tool_asks"));
        Assert.Equal(7, Count("SELECT count(*) FROM tool_ask_events"));
        Assert.Equal(0, Count("SELECT count(*) FROM tool_ask_events WHERE ask_id NOT IN (SELECT id FROM tool_asks)"));
        // The Not now hold reads the latest dismissal of the package's names; it is still there, as is the host's denial.
        Assert.Equal(2, Count("SELECT count(*) FROM tool_asks WHERE state = 'dismissed'"));
        Assert.Equal(HoursAgo(6), Scalar("SELECT decided_at FROM tool_asks WHERE team_id = 1 AND tool IN ('dotnet-sdk-10', 'dotnet-sdk-lts') AND state = 'dismissed' ORDER BY decided_at DESC LIMIT 1;"));
        Assert.Equal("quiet.example", Scalar("SELECT host FROM network_asks WHERE state = 'denied';"));

        // A day later the quiets are over: the Not nows and the denial go; the waiting and installing asks never do.
        _clock.Advance(TimeSpan.FromDays(1));
        preview = _logs.PrunePreview("approvals", "9999-12-31");
        Assert.Equal(2 + 4 + 1, preview.Count); // the two Not nows, their four events, the denial
        Assert.Equal(preview.Count, _logs.Prune("approvals", "9999-12-31"));
        Assert.Equal("installing,pending", Scalar("SELECT group_concat(state, ',') FROM (SELECT state FROM tool_asks ORDER BY state);"));
        Assert.Equal(3, Count("SELECT count(*) FROM tool_ask_events"));
        Assert.Equal(0, Count("SELECT count(*) FROM network_asks WHERE state = 'denied'"));
    }

    private string? Scalar(string sql)
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar() as string;
    }

    [Fact]
    public void PruningTranscripts_DeletesTheirFiles()
    {
        var old = Path.Combine(_db.Dir, "transcripts", "web", "DeveloperAda", "run-2.log");
        var preview = _logs.PrunePreview("transcripts", _logs.CutoffFor(30));
        Assert.Equal(1, preview.Count);
        Assert.Equal(1, preview.Files);
        Assert.Equal(1, _logs.Prune("transcripts", _logs.CutoffFor(30)));
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(Path.Combine(_db.Dir, "transcripts", "web", "DeveloperAda", "run-1.log")));
    }

    [Fact]
    public void Retention_DefaultsSetAndSweep()
    {
        Assert.Equal(365, _logs.RetentionDays("audit"));
        Assert.Equal(30, _logs.RetentionDays("transcripts"));
        Assert.Equal(14, _logs.RetentionDays("diagnostics"));
        _logs.SetRetention("gateway", 0);
        Assert.Equal(0, _logs.RetentionDays("gateway"));
        Assert.Throws<ArgumentException>(() => _logs.SetRetention(LogSources.Activity, 30));
        Assert.Throws<ArgumentException>(() => _logs.SetRetention("audit", -1));

        var swept = _logs.Sweep();
        Assert.Equal(1, swept["audit"]); // the 500-day-old entry
        Assert.False(swept.ContainsKey("gateway")); // kept forever now: its 400-day-old entry stays
        Assert.Equal(2, swept["transcripts"]); // the 40-day-old one, and the one whose file is gone
        Assert.Equal(3, Q(new LogQuery("gateway"))["total"]!.GetValue<long>());
    }

    [Fact]
    public void Diagnostics_AreWrittenByTheTee_ReadFilteredAndPrunedByDay()
    {
        var log = new DiagnosticLog(_db.Dir, "core", _clock);
        using (var tee = log.Tee(TextWriter.Null))
        {
            tee.WriteLine("web/DeveloperAda: cloned the team repository");
            tee.Write("Logs: pruned 3 entries\nsecond ");
            tee.WriteLine("line");
        }
        _clock.Advance(TimeSpan.FromDays(20));
        new DiagnosticLog(_db.Dir, "shell", _clock).Write("the core exited (1)");

        var all = Rows(Q(new LogQuery("diagnostics", AsOf: "9999")));
        Assert.Equal(4, all.Count);
        Assert.Equal("the core exited (1)", all[0]["text"]!.GetValue<string>());
        Assert.Single(Rows(Q(new LogQuery("diagnostics", Member: "web/DeveloperAda", AsOf: "9999"))));
        Assert.Single(Rows(Q(new LogQuery("diagnostics", Filters: new Dictionary<string, string> { ["origin"] = "shell" }, AsOf: "9999"))));

        var preview = new LogService(_db.Dir, _db.ConnectionString, _clock).PrunePreview("diagnostics", new LogService(_db.Dir, _db.ConnectionString, _clock).CutoffFor(14));
        Assert.Equal(3, preview.Count);
        Assert.Equal(3, new LogService(_db.Dir, _db.ConnectionString, _clock).Prune("diagnostics", preview.Cutoff));
        Assert.Single(Directory.GetFiles(Path.Combine(_db.Dir, "logs")));
    }

    [Fact]
    public void TheCloudLinkFile_IsReadAndPrunedInPlace()
    {
        File.WriteAllText(Path.Combine(_db.Dir, "cloud-link-audit.log"),
            $"{Ago(400)}\tviewer@example.com\tbus.tellManager\tdone\n{Ago(1)}\tviewer@example.com\tteams.pause\trefused: no\n");
        Assert.Equal(2, Q(new LogQuery("cloudlink"))["total"]!.GetValue<long>());
        Assert.Equal(1, _logs.Prune("cloudlink", _logs.CutoffFor(365)));
        Assert.Equal("teams.pause", Assert.Single(Rows(Q(new LogQuery("cloudlink"))))["method"]!.GetValue<string>());
    }

    // ---------------------------------------------------------------- calls

    [Fact]
    public async Task AReadOnlyViewerNeverPrunesOrSetsRetention_AndPruningNeedsAYes()
    {
        var rpc = new LogRpc(_logs);
        var ct = TestContext.Current.CancellationToken;
        using (Actor.Use(Actor.CloudViewer("viewer@example.com", "read")))
        {
            Assert.NotNull(await rpc.DispatchAsync("logs.query", new JsonObject { ["source"] = "audit" }, ct));
            foreach (var m in new[] { "logs.prunePreview", "logs.prune", "logs.setRetention" })
            {
                var e = await Assert.ThrowsAsync<RpcException>(() => rpc.DispatchAsync(m, new JsonObject { ["source"] = "audit", ["all"] = true }, ct));
                Assert.Equal(("forbidden", RemoteAccess.ReadOnlyRefusal), (e.Code, e.Message));
            }
        }
        using (Actor.Use(Actor.Window))
        {
            var preview = (JsonObject)(await rpc.DispatchAsync("logs.prunePreview", new JsonObject { ["source"] = "audit", ["olderThanDays"] = 365 }, ct))!;
            Assert.Equal(1, preview["count"]!.GetValue<long>());
            Assert.Equal("needs_confirm", (await Assert.ThrowsAsync<RpcException>(() => rpc.DispatchAsync("logs.prune", new JsonObject { ["source"] = "audit", ["olderThanDays"] = 365 }, ct))).Code);
            var done = (JsonObject)(await rpc.DispatchAsync("logs.prune", new JsonObject { ["source"] = "audit", ["before"] = preview["cutoff"]!.GetValue<string>(), ["confirm"] = true }, ct))!;
            Assert.Equal(1, done["deleted"]!.GetValue<long>());
            Assert.Equal("bad_params", (await Assert.ThrowsAsync<RpcException>(() => rpc.DispatchAsync("logs.query", new JsonObject { ["source"] = "nope" }, ct))).Code);
        }
    }

    [Fact]
    public void ACloudViewerReadsLogs_AFullViewerPrunesThem_AVisitorOnlyReads()
    {
        Assert.Null(RemoteAccess.Refusal("logs.query", null));
        Assert.Null(RemoteAccess.Refusal("logs.sources", null));
        Assert.Null(RemoteAccess.Refusal("logs.query", null, RemoteAccess.Read));
        Assert.Null(RemoteAccess.Refusal("logs.sources", null, RemoteAccess.Read));
        // A full viewer prunes and sets retention; a Visitor still only reads (not the prune preview either).
        Assert.Null(RemoteAccess.Refusal("logs.prune", null, RemoteAccess.Full));
        Assert.Null(RemoteAccess.Refusal("logs.setRetention", null, RemoteAccess.Full));
        Assert.Null(RemoteAccess.Refusal("logs.prunePreview", null, RemoteAccess.Full));
        Assert.Equal(RemoteAccess.ReadOnlyRefusal, RemoteAccess.Refusal("logs.prune", null, RemoteAccess.Read));
        Assert.Equal(RemoteAccess.ReadOnlyRefusal, RemoteAccess.Refusal("logs.setRetention", null, RemoteAccess.Read));
        Assert.Equal(RemoteAccess.ReadOnlyRefusal, RemoteAccess.Refusal("logs.prunePreview", null, RemoteAccess.Read));
    }

    [Fact]
    public void TheAuditKeepsChangesOnly()
    {
        foreach (var read in new[] { "integrations.asks", "monitor.steps", "bus.deliverables", "logs.query", "backlog.item", "agents.versionStatus" })
            Assert.True(AuditLog.IsReadOnly(read, null), read);
        Assert.True(AuditLog.IsReadOnly("teams.push", new JsonObject { ["teamId"] = 1 }));
        Assert.False(AuditLog.IsReadOnly("teams.push", new JsonObject { ["teamId"] = 1, ["on"] = false }));
        // teams.deliverableExpiry is audited when it sets the days, not when it reads them; an Extend is audited.
        Assert.True(AuditLog.IsReadOnly("teams.deliverableExpiry", new JsonObject { ["teamId"] = 1 }));
        Assert.False(AuditLog.IsReadOnly("teams.deliverableExpiry", new JsonObject { ["teamId"] = 1, ["days"] = 7 }));
        Assert.False(AuditLog.IsReadOnly("bus.deliverableExtend", new JsonObject { ["teamId"] = 1, ["deliverable"] = 4 }));
        Assert.False(AuditLog.IsReadOnly("teams.pause", null));
        Assert.False(AuditLog.IsReadOnly("logs.prune", null));
    }

    // ------------------------------------------------------------------ the edges of pruning approvals

    [Fact]
    public void ADenialAndANotNowAt23h59AreKept_At24h01Pruned()
    {
        static string Before(TimeSpan t) => (Now - t).ToString("O");
        var in24 = Before(TimeSpan.FromHours(23) + TimeSpan.FromMinutes(59));
        var past24 = Before(TimeSpan.FromHours(24) + TimeSpan.FromMinutes(1));
        Exec("""
            INSERT INTO network_asks (at, team_id, member, host, method, last_seen, state, decided_by, decided_at) VALUES
              (@in, 1, 'web/DeveloperAda', 'in24.example', 'CONNECT', @in, 'denied', 'pat', @in),
              (@past, 1, 'web/DeveloperAda', 'past24.example', 'CONNECT', @past, 'denied', 'pat', @past);
            """, ("@in", in24), ("@past", past24));
        var keptTool = ToolAsk("python-3", "dismissed", in24, in24, ("asked", in24), ("not now", in24));
        var goneTool = ToolAsk("nodejs-lts", "dismissed", past24, past24, ("asked", past24), ("not now", past24));
        var answered = Count("SELECT count(*) FROM integration_asks WHERE state <> 'pending'");

        var preview = _logs.PrunePreview("approvals", "9999-12-31");
        Assert.Equal(answered + 1 + 1 + 2, preview.Count); // tool-call answers, past24 denial, past24 Not now and its 2 events
        Assert.Equal(preview.Count, _logs.Prune("approvals", "9999-12-31"));
        Assert.Equal("in24.example", Scalar("SELECT group_concat(host) FROM network_asks WHERE state = 'denied';"));
        Assert.Equal(1, Count($"SELECT count(*) FROM tool_asks WHERE id = {keptTool}"));
        Assert.Equal(2, Count($"SELECT count(*) FROM tool_ask_events WHERE ask_id = {keptTool}"));
        Assert.Equal(0, Count($"SELECT count(*) FROM tool_asks WHERE id = {goneTool}"));
        Assert.Equal(0, Count($"SELECT count(*) FROM tool_ask_events WHERE ask_id = {goneTool}"));

        // Two more minutes: the 23h59 answers are now past 24 hours and go.
        _clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(1 + 1 + 2, _logs.Prune("approvals", "9999-12-31"));
        Assert.Equal(0, Count("SELECT count(*) FROM network_asks WHERE state = 'denied'"));
        Assert.Equal(0, Count("SELECT count(*) FROM tool_asks"));
    }

    [Fact]
    public void ThePreviewCountIsWhatIsDeleted_MixedNetworkAndToolAsks_AtEachCutoff()
    {
        Exec("""
            INSERT INTO network_asks (at, team_id, member, host, method, last_seen, state, scope, decided_by, decided_at) VALUES
              (@d400, 1, 'web/DeveloperAda', 'a.example', 'CONNECT', @d400, 'allowed', 'everywhere', 'pat', @d400),
              (@d400, 1, 'web/DeveloperAda', 'b.example', 'CONNECT', @d400, 'denied', NULL, 'pat', @d400),
              (@d40, 1, 'web/DeveloperAda', 'c.example', 'CONNECT', @d40, 'denied', NULL, 'pat', @d40),
              (@d700, 1, 'web/DeveloperAda', 'd.example', 'CONNECT', @d700, 'pending', NULL, NULL, NULL),
              (@d5, 1, 'web/DeveloperAda', 'e.example', 'CONNECT', @d5, 'allowed', 'agent', 'pat', @d5),
              (@d700, 1, 'web/DeveloperAda', 'f.example', 'CONNECT', @d700, 'denied', NULL, 'pat', @h2);
            """, ("@d400", Ago(400)), ("@d40", Ago(40)), ("@d700", Ago(700)), ("@d5", Ago(5)), ("@h2", (Now - TimeSpan.FromHours(2)).ToString("O")));
        ToolAsk("git", "installed", Ago(401), Ago(400), ("asked", Ago(401)), ("install", Ago(400)), ("installed", Ago(400)));
        ToolAsk("python-3", "installed", Ago(41), Ago(40), ("asked", Ago(41)), ("install", Ago(40)), ("failed", Ago(40)), ("install", Ago(40)), ("installed", Ago(40)));
        ToolAsk("gh", "dismissed", Ago(10), Ago(9), ("asked", Ago(10)), ("not now", Ago(9)));
        ToolAsk("node-lts", "pending", Ago(800), null, ("asked", Ago(800)), ("failed", Ago(799)));
        ToolAsk("dotnet-sdk-10", "installing", Ago(600), null, ("asked", Ago(600)), ("install", Ago(600)));
        // Asked 500 days ago, answered (Not now) 3 hours ago: kept by when it was answered and by its 24-hour quiet.
        ToolAsk("dotnet-sdk-lts", "dismissed", Ago(500), (Now - TimeSpan.FromHours(3)).ToString("O"), ("asked", Ago(500)), ("not now", Ago(0.1)));

        long Total() => Count("SELECT (SELECT count(*) FROM integration_asks) + (SELECT count(*) FROM network_asks) + (SELECT count(*) FROM tool_asks) + (SELECT count(*) FROM tool_ask_events)");
        foreach (var cutoff in new[] { _logs.CutoffFor(365), _logs.CutoffFor(30), _logs.CutoffFor(7), _logs.CutoffFor(1), "9999-12-31" })
        {
            var before = Total();
            var preview = _logs.PrunePreview("approvals", cutoff);
            var deleted = _logs.Prune("approvals", cutoff);
            Assert.Equal(preview.Count, deleted);
            Assert.Equal(before - deleted, Total());
            Assert.Equal(0, Count("SELECT count(*) FROM tool_ask_events WHERE ask_id NOT IN (SELECT id FROM tool_asks)"));
        }
        // What stays after pruning all: the waiting and installing tool asks and the recent Not now (with their events),
        // the waiting network ask and the recent denial.
        Assert.Equal("dotnet-sdk-10,dotnet-sdk-lts,node-lts", Scalar("SELECT group_concat(tool) FROM (SELECT tool FROM tool_asks ORDER BY tool);"));
        Assert.Equal(6, Count("SELECT count(*) FROM tool_ask_events"));
        Assert.Equal("d.example,f.example", Scalar("SELECT group_concat(host) FROM (SELECT host FROM network_asks ORDER BY host);"));
    }
}
