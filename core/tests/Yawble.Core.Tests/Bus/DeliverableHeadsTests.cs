using System.Globalization;
using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Storage;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// The deliverables' own rows (deliverable_heads, deliverable_teams): after any appends they say what the messages say,
/// the reads built on them (ended or not, a team's deliverables, every head) answer from them, and a database that held
/// messages before the tables existed has them filled by the migration. Fakes only: a temp SQLite file and a fake clock.
/// </summary>
public sealed class DeliverableHeadsTests
{
    /// <summary>What deliverable_heads holds, computed from the messages alone.</summary>
    private const string HeadsFromMessages =
        """
        SELECT correlation_id, min(occurred_at), max(occurred_at), count(*), max(seq),
               max(CASE WHEN type IN ('deliverable.completed', 'deliverable.closed', 'deliverable.expired') THEN seq END),
               max(CASE WHEN type LIKE 'agent.instruction.%' THEN seq END),
               min(CASE WHEN instr(source, '/') > 0 THEN seq END)
        FROM messages GROUP BY correlation_id ORDER BY correlation_id;
        """;

    private const string HeadsTable =
        "SELECT id, first_at, last_at, n, max_seq, last_end, last_instr, first_member FROM deliverable_heads ORDER BY id;";

    private static List<string> Rows(string connectionString, string sql, params (string Name, object Value)[] args)
    {
        using var c = new SqliteConnection(connectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read())
            list.Add(string.Join("|", Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "null" : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture))));
        return list;
    }

    /// <summary>The deliverables whose messages touch a team, read from the messages alone, newest activity first.</summary>
    private static List<long> OfTeamFromMessages(string connectionString, string team) =>
        [.. Rows(connectionString,
            """
            SELECT correlation_id FROM messages
            WHERE correlation_id IN (SELECT DISTINCT correlation_id FROM messages WHERE source LIKE $src ESCAPE '!' OR type LIKE $ins ESCAPE '!')
            GROUP BY correlation_id ORDER BY max(seq) DESC;
            """,
            ("$src", Escaped(team) + "/%"), ("$ins", Escaped("agent.instruction." + team) + "/%")).Select(long.Parse)];

    private static string Escaped(string s) => s.Replace("!", "!!").Replace("%", "!%").Replace("_", "!_");

    /// <summary>Three deliverables over two teams: one done and reopened, one closed, one open with a person's message only.</summary>
    private static (long A, long B, long C) Seed(BusStore store, DeliverableExpiryTests.ManualClock clock)
    {
        Message Add(string type, string source, long? cause = null)
        {
            clock.Advance(TimeSpan.FromMinutes(7));
            return store.Append(new NewMessage(type, "{}", source, cause));
        }
        var a = Add("agent.instruction.Alpha/Manager", "user");
        var b = Add("agent.instruction.Beta_1/Manager", "user");
        var a2 = Add("agent.instruction.Alpha/Dev", "Alpha/Manager", a.Seq);
        var a3 = Add("agent.completed", "Alpha/Dev", a2.Seq);
        Add("agent.instruction.BETA_1/Dev", "Alpha/Manager", a3.Seq);       // Alpha's deliverable reaches the other team
        var aDone = Add(MessageTypes.DeliverableCompleted, "Alpha/Manager", a3.Seq);
        var b2 = Add("agent.completed", "beta_1/Manager", b.Seq);
        Add(MessageTypes.DeliverableClosed, "user", b2.Seq);
        var c = Add("note.person", "user");
        Add("agent.instruction.Alpha/Manager", "user", aDone.Seq);          // new activity reopens Alpha's
        return (a.Seq, b.Seq, c.Seq);
    }

    [Fact]
    public void AfterAppends_TheRowsSayWhatTheMessagesSay()
    {
        using var db = new TempDb().WithTeams("Alpha", "Beta_1");
        var clock = new DeliverableExpiryTests.ManualClock(new DateTimeOffset(2026, 11, 18, 9, 0, 0, TimeSpan.Zero));
        using var store = new BusStore(db.ConnectionString, clock);

        var (a, b, c) = Seed(store, clock);

        Assert.Equal(Rows(db.ConnectionString, HeadsFromMessages), Rows(db.ConnectionString, HeadsTable));
        Assert.Equal(3, Rows(db.ConnectionString, HeadsTable).Count);
        Assert.Equal(["alpha|" + a, "beta_1|" + a, "beta_1|" + b],
            Rows(db.ConnectionString, "SELECT team, deliverable FROM deliverable_teams ORDER BY team, deliverable;"));
        Assert.Empty(Rows(db.ConnectionString, "SELECT 1 FROM deliverable_teams WHERE deliverable = $c;", ("$c", c)));
    }

    [Fact]
    public void Ended_IsAnEndWithNoInstructionAfterIt()
    {
        using var db = new TempDb().WithTeams("Alpha", "Beta_1");
        var clock = new DeliverableExpiryTests.ManualClock(new DateTimeOffset(2026, 11, 18, 9, 0, 0, TimeSpan.Zero));
        using var store = new BusStore(db.ConnectionString, clock);

        var (a, b, c) = Seed(store, clock);

        Assert.False(store.DeliverableEnded(a)); // completed, then an instruction came
        Assert.True(store.DeliverableEnded(b));  // closed
        Assert.False(store.DeliverableEnded(c)); // never ended
        Assert.False(store.DeliverableEnded(999_999));

        var end = store.Append(new NewMessage(MessageTypes.DeliverableExpired, "{}", "app", a));
        Assert.True(store.DeliverableEnded(a));
        store.Append(new NewMessage("agent.completed", "{}", "Alpha/Dev", end.Seq)); // not an instruction: it stays ended
        Assert.True(store.DeliverableEnded(a));
    }

    [Theory]
    [InlineData("Alpha")]
    [InlineData("alpha")]
    [InlineData("Beta_1")]
    [InlineData("BETA_1")]
    [InlineData("Beta%1")]  // % and _ in a name are plain characters
    [InlineData("Betax1")]
    [InlineData("Alph")]
    [InlineData("Gamma")]
    public void ATeamsDeliverables_AreTheOnesItsMessagesTouch_NewestActivityFirst(string team)
    {
        using var db = new TempDb().WithTeams("Alpha", "Beta_1");
        var clock = new DeliverableExpiryTests.ManualClock(new DateTimeOffset(2026, 11, 18, 9, 0, 0, TimeSpan.Zero));
        using var store = new BusStore(db.ConnectionString, clock);
        Seed(store, clock);

        var got = store.DeliverablesOf(team, -1);

        Assert.Equal(OfTeamFromMessages(db.ConnectionString, team), got.Select(d => d.Id));
        var heads = store.DeliverableHeads().ToDictionary(h => h.Id);
        Assert.All(got, d => Assert.Equal((heads[d.Id].First, heads[d.Id].Last, heads[d.Id].Count), (d.First, d.Last, d.Count)));
        Assert.Equal(got.Take(1).Select(d => d.Id), store.DeliverablesOf(team, 1).Select(d => d.Id));
    }

    [Fact]
    public void EveryHead_CarriesItsRootItsFirstMemberAndItsEnd()
    {
        using var db = new TempDb().WithTeams("Alpha", "Beta_1");
        var clock = new DeliverableExpiryTests.ManualClock(new DateTimeOffset(2026, 11, 18, 9, 0, 0, TimeSpan.Zero));
        using var store = new BusStore(db.ConnectionString, clock);
        var (a, b, c) = Seed(store, clock);

        var heads = store.DeliverableHeads();

        Assert.Equal([a, c, b], heads.Select(h => h.Id)); // newest activity first
        var ha = heads[0];
        Assert.False(ha.Ended);
        Assert.Equal(6, ha.Count);
        Assert.Equal("agent.instruction.Alpha/Manager", ha.Root!.Type);
        Assert.Equal("Alpha/Manager", ha.FirstMemberSource);
        var hb = heads[2];
        Assert.True(hb.Ended);
        Assert.Equal(MessageTypes.DeliverableClosed, hb.EndType);
        Assert.Equal(hb.Last, hb.EndAt);
        Assert.Equal("beta_1/Manager", hb.FirstMemberSource);
        Assert.Null(heads[1].FirstMemberSource);
    }

    /// <summary>
    /// A database from the version before the tables: its messages were written without them. The migration fills them,
    /// and appends after it go on from there.
    /// </summary>
    [Fact]
    public void ADatabaseThatAlreadyHoldsMessages_HasItsRowsFilledByTheMigration()
    {
        var dir = Directory.CreateTempSubdirectory("yawble-heads-").FullName;
        try
        {
            var cs = $"Data Source={Path.Combine(dir, "yawble.db")};Pooling=False";
            using (var c = new SqliteConnection(cs))
            {
                c.Open();
                void Exec(string sql)
                {
                    using var cmd = c.CreateCommand();
                    cmd.CommandText = sql;
                    cmd.ExecuteNonQuery();
                }
                Exec("CREATE TABLE schema_migrations (name TEXT PRIMARY KEY NOT NULL, applied_at TEXT NOT NULL) STRICT;");
                foreach (var name in SchemaMigrator.Available.Where(n => string.CompareOrdinal(n, "0072") < 0))
                {
                    using var stream = typeof(SchemaMigrator).Assembly.GetManifestResourceStream("Yawble.Core.Migrations." + name + ".sql")!;
                    var sql = new StreamReader(stream).ReadToEnd();
                    Exec(sql.Contains(SchemaMigrator.ForeignKeysOffMarker, StringComparison.Ordinal) ? "PRAGMA foreign_keys=OFF;" : "PRAGMA foreign_keys=ON;");
                    Exec("BEGIN;" + sql + ";COMMIT;");
                    Exec($"INSERT INTO schema_migrations (name, applied_at) VALUES ('{name}', 'then');");
                }
                Exec("""
                    INSERT INTO teams (name, created_at) VALUES ('Alpha', 'then'), ('Beta', 'then');
                    INSERT INTO messages (seq, type, payload, source, correlation_id, causation_seq, depth, occurred_at) VALUES
                        (1, 'agent.instruction.Alpha/Manager', '{}', 'user', 1, NULL, 0, '2026-11-01T09:00:00.0000000+00:00'),
                        (2, 'agent.instruction.Alpha/Dev', '{}', 'Alpha/Manager', 1, 1, 1, '2026-11-01T09:05:00.0000000+00:00'),
                        (3, 'agent.instruction.Beta/Manager', '{}', 'user', 3, NULL, 0, '2026-11-01T09:06:00.0000000+00:00'),
                        (4, 'agent.completed', '{}', 'Alpha/Dev', 1, 2, 2, '2026-11-01T09:30:00.0000000+00:00'),
                        (5, 'deliverable.completed', '{}', 'Alpha/Manager', 1, 4, 3, '2026-11-01T09:31:00.0000000+00:00'),
                        (6, 'agent.instruction.alpha/Dev', '{}', 'Beta/Manager', 3, 3, 1, '2026-11-01T09:40:00.0000000+00:00'),
                        (7, 'deliverable.expired', '{"endedAt":"2026-11-01T09:40:00.0000000+00:00"}', 'app', 3, 6, 2, '2026-11-09T09:40:00.0000000+00:00'),
                        (8, 'note.person', '{}', 'user', 8, NULL, 0, '2026-11-10T08:00:00.0000000+00:00');
                    """);
            }

            Assert.Equal(["0072_deliverable_heads"], SchemaMigrator.Migrate(cs).Where(n => n.StartsWith("0072", StringComparison.Ordinal)));

            Assert.Equal(Rows(cs, HeadsFromMessages), Rows(cs, HeadsTable));
            Assert.Equal(["1|5|2|2", "3|7|6|6", "8|null|null|null"], Rows(cs, "SELECT id, last_end, last_instr, first_member FROM deliverable_heads ORDER BY id;"));
            Assert.Equal(["alpha|1", "alpha|3", "beta|3"], Rows(cs, "SELECT team, deliverable FROM deliverable_teams ORDER BY team, deliverable;"));

            using var store = new BusStore(cs);
            Assert.True(store.DeliverableEnded(1));
            Assert.True(store.DeliverableEnded(3));
            Assert.Equal([3L, 1L], store.DeliverablesOf("Alpha", -1).Select(d => d.Id));
            store.Append(new NewMessage("agent.instruction.Alpha/Manager", "{}", "user", 5)); // reopens the first
            Assert.False(store.DeliverableEnded(1));
            Assert.Equal(Rows(cs, HeadsFromMessages), Rows(cs, HeadsTable));
            Assert.Equal([1L, 3L], store.DeliverablesOf("alpha", -1).Select(d => d.Id));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
