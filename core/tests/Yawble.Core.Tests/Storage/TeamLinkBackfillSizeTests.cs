using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Storage;

namespace Yawble.Core.Tests.Storage;

/// <summary>
/// The team-id backfill (0099) on a database of a real computer's size: 30 teams and about 172,000 rows across the ten
/// tables it links, some names in another letter case, some written as "Team/Member", some naming a team that no longer
/// exists. Every linkable row is linked, the rest are counted, and the step is quick. Its time and the counts are written
/// to the test's output (and appended to the file YAWBLE_TIMING_FILE names, when set). Fakes only: a temp SQLite file.
/// </summary>
public sealed class TeamLinkBackfillSizeTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-0099-size-").FullName;
    private string Cs => $"Data Source={Path.Combine(_dir, "yawble.db")};Pooling=False";

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // Each table: its row count, and the INSERT that makes them from n (1..count). The team named by row n: 'Team k'
    // with k = n % 30 + 1, upper-cased for every 7th row; every 50th row names 'Gone k', a team no longer there.
    private const string TeamOfN =
        "CASE WHEN n % 50 = 0 THEN 'Gone ' || (n % 30 + 1) WHEN n % 7 = 0 THEN upper('Team ' || (n % 30 + 1)) ELSE 'Team ' || (n % 30 + 1) END";

    private static readonly (string Table, int Rows, string Insert)[] Tables =
    [
        ("board_cards", 20_000, $"INSERT INTO board_cards (team, member, title, body, status, lane, deliverable, created_at, updated_at) SELECT {TeamOfN}, 'Dev' || (n % 5), 'Card ' || n, 'a body of a card, about a line long, as most are', 'done', 'done', n, '2026-01-01', '2026-01-01' FROM n"),
        ("backlog_items", 2_000, $"INSERT INTO backlog_items (team, dispatched_team, title, body, position, created_at, updated_at) SELECT CASE WHEN n % 4 = 0 THEN NULL ELSE {TeamOfN} END, {TeamOfN}, 'Item ' || n, '', n, '2026-01-01', '2026-01-01' FROM n"),
        ("backlog_dispatches", 4_000, $"INSERT INTO backlog_dispatches (item_id, team, deliverable, dispatched_at) SELECT n % 2000 + 1, {TeamOfN}, n, '2026-01-01' FROM n"),
        ("code_events", 30_000, $"INSERT INTO code_events (kind, team, member, branch, sha, message, at, recorded_at) SELECT 'commit', {TeamOfN}, 'Dev' || (n % 5), 'members/dev', printf('%040d', n), 'a commit message', '2026-01-01', '2026-01-01' FROM n"),
        ("deliverable_teams", 20_000, $"INSERT INTO deliverable_teams (team, deliverable) SELECT lower({TeamOfN}), n FROM n"),
        ("integration_calls", 50_000, $"INSERT INTO integration_calls (at, integration, team, member, args, decision) SELECT '2026-01-01', 'gh', CASE WHEN n % 10 = 0 THEN NULL ELSE {TeamOfN} END, {TeamOfN} || '/Dev', '[\"pr\",\"list\"]', 'allowed' FROM n"),
        ("concierge_messages", 10_000, $"INSERT INTO concierge_messages (conversation_id, role, text, at, team) SELECT 'c-' || (n % 20), CASE WHEN n % 3 = 0 THEN 'update' ELSE 'user' END, 'a message', '2026-01-01', CASE WHEN n % 3 = 0 THEN {TeamOfN} END FROM n"),
        ("concierge_watches", 1_000, $"INSERT INTO concierge_watches (conversation_id, team, what, since_seq, created_at, expires_at, state) SELECT 'c-' || (n % 20), {TeamOfN}, 'the release', 0, '2026-01-01', '2026-01-02', 'done' FROM n"),
        ("run_records", 30_000, $"INSERT INTO run_records (run_key, team, member, cli, kind, backend, started_at) SELECT 'r-' || n, CASE WHEN n % 25 = 0 THEN '_concierge' ELSE {TeamOfN} END, 'Dev' || (n % 5), 'claude', 'headless', 'wxc', '2026-01-01' FROM n"),
        ("script_tells", 5_000, $"INSERT INTO script_tells (run_id, ordinal, fingerprint, deliverable, team, member) SELECT n, 0, 'f', n, {TeamOfN}, 'Poller' FROM n"),
    ];

    [Fact]
    public void TheBackfill_OnARealSizedDatabase_LinksEveryKnownName_AndIsQuick()
    {
        TeamLinkTests.MigrateBefore(Cs, "0099_team_links");
        using (var c = new SqliteConnection(Cs))
        {
            c.Open();
            using (var off = c.CreateCommand())
            {
                off.CommandText = "PRAGMA foreign_keys=OFF;"; // tells without their script runs: only their team matters here
                off.ExecuteNonQuery();
            }
            using var tx = c.BeginTransaction();
            Run(c, tx, "WITH RECURSIVE n(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM n WHERE n < 30) INSERT INTO teams (name, created_at) SELECT 'Team ' || n, 'then' FROM n;");
            Run(c, tx, "WITH RECURSIVE n(n) AS (SELECT 0 UNION ALL SELECT n + 1 FROM n WHERE n < 19) INSERT INTO concierge_conversations (id, title, cli, created_at, updated_at) SELECT 'c-' || n, 'chat', 'claude', 't', 't' FROM n;");
            foreach (var (_, rows, insert) in Tables)
                Run(c, tx, $"WITH RECURSIVE n(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM n WHERE n < {rows}) {insert};");
            tx.Commit();
        }
        var size = new FileInfo(Path.Combine(_dir, "yawble.db")).Length;

        var lines = new List<string>();
        var clock = Stopwatch.StartNew();
        SchemaMigrator.Migrate(Cs, null, lines.Add);
        clock.Stop();

        var total = Tables.Sum(t => t.Rows);
        var report = new List<string>
        {
            $"0099 backfill: {total} rows in {Tables.Length} tables, 30 teams, database {size / 1024} KiB before: {clock.ElapsedMilliseconds} ms",
        };
        report.AddRange(lines);
        foreach (var line in report) output.WriteLine(line);
        if (Environment.GetEnvironmentVariable("YAWBLE_TIMING_FILE") is { Length: > 0 } file) File.AppendAllLines(file, report);

        using var db = new SqliteConnection(Cs);
        db.Open();
        foreach (var (table, name, id) in TeamLink.Links)
        {
            // Every row whose name is a team's, in any case, got that team's id; no other row got one.
            Assert.Equal(0L, Scalar(db, $"SELECT count(*) FROM {table} t WHERE t.{name} IS NOT NULL AND t.{id} IS NOT (SELECT tm.id FROM teams tm WHERE tm.name = t.{name});"));
        }
        Assert.Contains("team links: board_cards.team: 19600 linked to their team, 400 name no team (left unlinked)", lines);
        Assert.Contains("team links: run_records.team: 28800 linked to their team, 1200 name no team (left unlinked)", lines); // the Concierge's runs
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(60), report[0]);
    }

    private static void Run(SqliteConnection c, SqliteTransaction tx, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static object? Scalar(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }
}
