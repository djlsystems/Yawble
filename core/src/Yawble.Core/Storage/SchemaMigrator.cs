using System.Reflection;
using Microsoft.Data.Sqlite;

namespace Yawble.Core.Storage;

/// <summary>
/// Applies the embedded Storage/Migrations/NNNN_name.sql files in order, each once, each in its own
/// transaction, and records them in schema_migrations. Append-only.
/// </summary>
public static class SchemaMigrator
{
    private const string ResourcePrefix = "Yawble.Core.Migrations.";

    /// <summary>Every migration shipped in this build, in order (e.g. "0001_baseline").</summary>
    public static IReadOnlyList<string> Available { get; } = typeof(SchemaMigrator).Assembly
        .GetManifestResourceNames()
        .Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal) && n.EndsWith(".sql", StringComparison.Ordinal))
        .Select(n => n[ResourcePrefix.Length..^4])
        .Order(StringComparer.Ordinal)
        .ToArray();

    /// <summary>Brings the database up to date and returns the full list of applied migrations.</summary>
    public static IReadOnlyList<string> Migrate(string connectionString) => Migrate(connectionString, null);

    /// <summary>
    /// Brings the database up to date. When <paramref name="beforeFirstPending"/> is given, an existing database with at
    /// least one pending migration is handed to it once (with the name of the first pending migration) before anything is
    /// applied; if it throws, nothing is applied and a <see cref="MigrationBackupException"/> says why.
    /// A database that holds a migration this build does not ship was written by a newer version of the app: nothing is
    /// applied, nothing is backed up, and a <see cref="DatabaseNewerException"/> says so.
    /// </summary>
    public static IReadOnlyList<string> Migrate(string connectionString, Action<SqliteConnection, string>? beforeFirstPending) =>
        Migrate(connectionString, beforeFirstPending, null);

    /// <summary>
    /// As <see cref="Migrate(string, Action{SqliteConnection, string}?)"/>; a migration that reports what it did
    /// (<see cref="Reports"/>) writes its lines to <paramref name="log"/>.
    /// </summary>
    public static IReadOnlyList<string> Migrate(string connectionString, Action<SqliteConnection, string>? beforeFirstPending, Action<string>? log)
    {
        var dataSource = new SqliteConnectionStringBuilder(connectionString).DataSource;
        var existed = !string.IsNullOrEmpty(dataSource) && dataSource != ":memory:" && File.Exists(dataSource) && new FileInfo(dataSource).Length > 0;
        using var connection = Db.OpenBare(connectionString);
        Execute(connection, null, "PRAGMA journal_mode=WAL;");
        Execute(connection, null, "PRAGMA foreign_keys=ON;");
        Execute(connection, null,
            "CREATE TABLE IF NOT EXISTS schema_migrations (name TEXT PRIMARY KEY NOT NULL, applied_at TEXT NOT NULL) STRICT;");

        var applied = Applied(connection);
        var unknown = applied.Where(n => !Available.Contains(n)).Order(StringComparer.Ordinal).ToList();
        if (unknown.Count > 0) throw new DatabaseNewerException(unknown);
        var pending = Available.Where(n => !applied.Contains(n)).ToList();
        if (existed && beforeFirstPending is not null && pending.Count > 0)
        {
            try { beforeFirstPending(connection, pending[0]); }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                throw new MigrationBackupException(
                    $"the database was not updated, because the backup before the update failed: {e.Message}", e);
            }
        }
        foreach (var name in pending)
        {
            var sql = ReadMigration(name);
            // A migration that rebuilds a table other tables point at (SQLite's 12-step table change) runs with foreign
            // keys off, so dropping the old table cascades into nothing; the keys are checked before it commits.
            var keysOff = sql.StartsWith(ForeignKeysOffMarker, StringComparison.Ordinal);
            if (keysOff) Execute(connection, null, "PRAGMA foreign_keys=OFF;");
            try
            {
                using var tx = connection.BeginTransaction();
                Execute(connection, tx, sql);
                if (CodeSteps.TryGetValue(name, out var step)) step(connection, tx, log);
                if (keysOff) CheckForeignKeys(connection, tx, name);
                if (log is not null && Reports.TryGetValue(name, out var report)) report(connection, tx, log);
                connection.Exec(tx, "INSERT INTO schema_migrations (name, applied_at) VALUES ($n, $t);", ("$n", name), ("$t", DateTimeOffset.UtcNow.ToString("O")));
                tx.Commit();
            }
            finally
            {
                if (keysOff) Execute(connection, null, "PRAGMA foreign_keys=ON;");
            }
        }
        return Applied(connection).Order(StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// Migrations whose rows need code SQL cannot say (a rule written once, in C#): run right after the migration's SQL,
    /// in its transaction, so the step and the schema change commit or roll back together. The last argument is the log, or null.
    /// </summary>
    private static readonly Dictionary<string, Action<SqliteConnection, SqliteTransaction, Action<string>?>> CodeSteps = new(StringComparer.Ordinal)
    {
        // Every existing team gets its uid and key.
        ["0098_team_keys"] = (c, tx, _) => Teams.TeamKeys.Backfill(c, tx),
        // Every existing Connection gets its uid.
        ["0104_connection_uid"] = (c, tx, _) => Connections.ConnectionUids.Backfill(c, tx),
        // Every absolute machine path a team points at is copied into team_bindings.
        ["0108_team_bindings"] = (c, tx, _) => Teams.TeamBindings.Backfill(c, tx),
        // Everything stored for either of the two former Grok agents moves to the one Grok agent.
        [Agents.Profiles.GrokMove.Migration] = Agents.Profiles.GrokMove.Migrate,
    };

    /// <summary>
    /// Migrations that say what they did, once, right after they ran (in their own transaction): the team links say how
    /// many rows of each table found their team and how many name no team.
    /// </summary>
    private static readonly Dictionary<string, Action<SqliteConnection, SqliteTransaction, Action<string>>> Reports = new(StringComparer.Ordinal)
    {
        ["0099_team_links"] = TeamLink.LogBackfill,
    };

    /// <summary>The first line of a migration that runs with foreign keys off (see <see cref="Migrate(string, Action{SqliteConnection, string}?)"/>).</summary>
    public const string ForeignKeysOffMarker = "-- yawble:foreign-keys-off";

    private static void CheckForeignKeys(SqliteConnection connection, SqliteTransaction tx, string name)
    {
        using var cmd = connection.Command(tx, "PRAGMA foreign_key_check;");
        using var reader = cmd.ExecuteReader();
        if (reader.Read())
            throw new InvalidOperationException($"migration {name} left a broken foreign key in {reader.GetString(0)}");
    }

    private static HashSet<string> Applied(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT name FROM schema_migrations;";
        using var reader = cmd.ExecuteReader();
        var set = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read()) set.Add(reader.GetString(0));
        return set;
    }

    private static string ReadMigration(string name)
    {
        using var stream = typeof(SchemaMigrator).Assembly.GetManifestResourceStream(ResourcePrefix + name + ".sql")
            ?? throw new InvalidOperationException($"migration {name} is not embedded");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static void Execute(SqliteConnection connection, SqliteTransaction? tx, string sql)
    {
        connection.Exec(tx, sql);
    }
}

/// <summary>
/// The database holds changes this version of the app does not know: a newer version wrote it. This version must not
/// open it (it would read and write tables whose shape it does not know), so the start stops here.
/// </summary>
public sealed class DatabaseNewerException(IReadOnlyList<string> unknown) : Exception(
    $"This is an older version of Yawble ({CoreInfo.Version}) than the one that last used your data. " +
    "Your data was changed by a newer version, and this one cannot read it safely, so it did not start and changed nothing. " +
    "Install the newest version of Yawble and start it again. " +
    $"(Database changes this version does not know: {string.Join(", ", unknown)}.)")
{
    /// <summary>The applied migrations this build does not ship, in order.</summary>
    public IReadOnlyList<string> Unknown { get; } = unknown;
}

/// <summary>The backup before a database update failed, so the update was not run.</summary>
public sealed class MigrationBackupException(string message, Exception inner) : Exception(message, inner);
