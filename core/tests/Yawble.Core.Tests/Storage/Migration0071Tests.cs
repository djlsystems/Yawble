using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Scripts;
using Yawble.Core.Storage;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Storage;

/// <summary>
/// Migration 0071: a script stands alone and teams use it. A database at 0070 with scripts on two teams (two of them
/// with the same key), their runs, saved values, waiting tells, triggers, setting values, chat, breakpoints, a waiting
/// folder fire and a proposal is brought up to date, and the app's start step (<see cref="ScriptFolderMove"/>) gives the
/// second script of a key its new key and moves every folder. Nothing is lost: every script is a script enabled on its
/// one team with everything it had. Fakes only: a temp SQLite file and temp folders.
/// </summary>
public sealed class Migration0071Tests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-0071-").FullName;
    private string Cs => $"Data Source={Path.Combine(_dir, "yawble.db")};Pooling=False";
    private string Root => Path.Combine(_dir, "scripts");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>A database with every migration before 0071 applied (as the version before left it).</summary>
    private void At0070()
    {
        using var c = Open();
        Exec(c, "CREATE TABLE schema_migrations (name TEXT PRIMARY KEY NOT NULL, applied_at TEXT NOT NULL) STRICT;");
        foreach (var name in SchemaMigrator.Available.Where(n => string.CompareOrdinal(n, "0071") < 0))
        {
            using var stream = typeof(SchemaMigrator).Assembly.GetManifestResourceStream("Yawble.Core.Migrations." + name + ".sql")!;
            var sql = new StreamReader(stream).ReadToEnd();
            Exec(c, sql.Contains(SchemaMigrator.ForeignKeysOffMarker, StringComparison.Ordinal) ? "PRAGMA foreign_keys=OFF;" : "PRAGMA foreign_keys=ON;");
            Exec(c, "BEGIN;" + sql + ";COMMIT;");
            Exec(c, $"INSERT INTO schema_migrations (name, applied_at) VALUES ('{name}', 'then');");
        }
        Exec(c, "PRAGMA foreign_keys=ON;");
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(Cs);
        c.Open();
        return c;
    }

    private static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private string? Scalar(string sql)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToString(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private List<string> Rows(string sql)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read())
            list.Add(string.Join("|", Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "null" : Convert.ToString(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture))));
        return list;
    }

    /// <summary>A script's folder as the version before kept it: <c>&lt;root&gt;/&lt;team id&gt;/&lt;key&gt;</c>, with something in .git and a file.</summary>
    private void OldFolder(long team, string key, string main)
    {
        var folder = Path.Combine(Root, team.ToString(), key);
        Directory.CreateDirectory(Path.Combine(folder, ".git"));
        File.WriteAllText(Path.Combine(folder, ".git", "HEAD"), "ref: refs/heads/main\n");
        File.WriteAllText(Path.Combine(folder, "main.js"), main);
    }

    /// <summary>
    /// Two teams. Alpha Team (1) has "logger" (script 3). Beta (2) has its own "logger" (script 5) and "sorter" (script 6).
    /// Scripts 1, 2 and 4 and some runs were deleted before: the counters are past them.
    /// </summary>
    private void Seed()
    {
        using var c = Open();
        Exec(c, """
            INSERT INTO teams (id, name, created_at) VALUES (1, 'Alpha Team', 'now'), (2, 'Beta', 'now');
            INSERT INTO members (id, team_id, name, role, created_at, kind, settings) VALUES
                (10, 1, 'Manager', 'manager', 'now', 'agent', NULL),
                (11, 1, 'Logger', 'member', 'now', 'script', '{"threshold":0.6}'),
                (21, 2, 'Logger', 'member', 'now', 'script', '{"threshold":0.9}'),
                (22, 2, 'Sorter', 'member', 'now', 'script', NULL);
            -- The question the script's failures raised, still open (0131 clears a decision that is no message of the script's team).
            INSERT INTO messages (seq, type, payload, source, correlation_id, depth, occurred_at) VALUES
                (44, 'decision.needed', '{}', 'Alpha Team/Logger', 44, 0, '2026-11-01T00:00:00.0000000+00:00');
            INSERT INTO scripts (id, team_id, key, name, description, member_id, saved_commit, timeout_min, max_tells, failure_decision_seq, created_at, updated_at, code_agent, code_model) VALUES
                (3, 1, 'logger', 'Logger', 'Logs sessions.', 11, 'aaa111', 5, 3, 44, 'c3', 'u3', 'claude', 'big-model'),
                (5, 2, 'logger', 'Logger', 'Beta''s own logger.', 21, NULL, NULL, 20, NULL, 'c5', 'u5', NULL, NULL),
                (6, 2, 'sorter', 'Sorter', '', 22, 'ccc333', 60, 7, NULL, 'c6', 'u6', 'codex', NULL);
            UPDATE sqlite_sequence SET seq = 9 WHERE name = 'scripts';
            INSERT INTO script_runs (id, script_id, started_by, input, status, exit_code, reason, result, commit_sha, test, working, restarts, started_at, ended_at, log, debug) VALUES
                (30, 3, 'trigger:7', '{"kind":"every"}', 'succeeded', 0, NULL, '{"ok":true}', 'aaa111', 0, 0, 1, 's30', 'e30', 'alpha ran', 0),
                (31, 3, 'person', NULL, 'failed', 2, 'main.js:3 TypeError', NULL, NULL, 0, 1, 0, 's31', 'e31', 'alpha failed', 1),
                (32, 5, 'test:concierge', NULL, 'succeeded', 0, NULL, NULL, NULL, 1, 1, 0, 's32', 'e32', 'beta test', 0),
                (33, 6, 'tell', '{"kind":"tell","text":"go"}', 'running', NULL, NULL, NULL, 'ccc333', 0, 0, 0, 's33', NULL, 'sorting', 0);
            UPDATE sqlite_sequence SET seq = 40 WHERE name = 'script_runs';
            INSERT INTO script_tells (run_id, ordinal, fingerprint, deliverable, team, member) VALUES (33, 0, 'f0', 71, 'Beta', 'Dev'), (33, 1, 'f1', 72, 'Beta', 'Dev');
            INSERT INTO script_saved (script_id, test, name, value) VALUES (3, 0, 'seen', '["a.jpg"]'), (5, 0, 'seen', '["b.jpg"]'), (5, 1, 'seen', '["t.jpg"]'), (6, 0, 'count', '4');
            INSERT INTO triggers (id, team_id, member_id, name, kind, interval_sec, instruction, created_at, updated_at) VALUES
                (7, 1, 11, 'Every ten minutes', 'every', 600, '', 'now', 'now'),
                (8, 2, 22, 'Hourly', 'every', 3600, '', 'now', 'now');
            INSERT INTO script_code_messages (script_id, role, text, at) VALUES (3, 'user', 'make it log more', 'm1'), (5, 'user', 'why does it fail', 'm2'), (5, 'assistant', 'fixed', 'm3');
            INSERT INTO script_breakpoints (script_id, path, line) VALUES (3, 'main.js', 4), (5, 'main.js', 9), (5, 'lib/a.js', 2);
            INSERT INTO app_defaults (key, value, updated_at) VALUES ('scripts.folderQueue.6', '[{"source":"trigger:8"}]', 'now');
            INSERT INTO script_proposals (team_id, name, does, replaces, proposed_by, state, script_id, created_at, answered_at) VALUES
                (2, 'Sorter', 'sorts', 'hand sorting', 'Manager', 'created', 6, 'p1', 'p2'),
                (1, 'Mailer', 'mails', 'hand mailing', 'Manager', 'open', NULL, 'p3', NULL);
            """);
        OldFolder(1, "logger", "// alpha's logger\n");
        OldFolder(2, "logger", "// beta's logger\n");
        OldFolder(2, "sorter", "// sorter\n");
        var undo = Path.Combine(Root, ".code", "2", "logger", "undo");
        Directory.CreateDirectory(undo);
        File.WriteAllText(Path.Combine(undo, "main.js"), "// before the turn\n");
    }

    private (ScriptStore Store, ScriptFolders Folders) Scripts() =>
        (new ScriptStore(Cs), new ScriptFolders(Root, new HostGit(Path.Combine(_dir, "gitconfig-empty"))));

    [Fact]
    public void EveryScriptBecomesAScriptEnabledOnItsOneTeam_WithEverythingItHad()
    {
        At0070();
        Seed();
        SchemaMigrator.Migrate(Cs);
        Assert.Equal("ok", Scalar("PRAGMA integrity_check;"));
        Assert.Empty(Rows("PRAGMA foreign_key_check;"));

        // The scripts keep their ids, names, saved versions and their Concierge's agent and model; the second "logger" waits for its key.
        Assert.Equal(["3|logger|Logger|Logs sessions.|aaa111|claude|big-model|1/logger|c3|u3", "5|~5|Logger|Beta's own logger.|null|null|null|2/logger|c5|u5", "6|sorter|Sorter||ccc333|codex|null|2/sorter|c6|u6"],
            Rows("SELECT id, key, name, description, saved_commit, code_agent, code_model, folder, created_at, updated_at FROM scripts ORDER BY id;"));
        // Each has one use, with the script's id: its team, its member and what was the team's.
        Assert.Equal(["3|3|1|11|5|3|44|c3", "5|5|2|21|null|20|null|c5", "6|6|2|22|60|7|null|c6"],
            Rows("SELECT id, script_id, team_id, member_id, timeout_min, max_tells, failure_decision_seq, created_at FROM script_uses ORDER BY id;"));
        // Runs with their output, and their waiting tells.
        Assert.Equal(["30|3|trigger:7|{\"kind\":\"every\"}|succeeded|0|null|{\"ok\":true}|aaa111|0|0|1|s30|e30|alpha ran|0",
                "31|3|person|null|failed|2|main.js:3 TypeError|null|null|0|1|0|s31|e31|alpha failed|1",
                "32|5|test:concierge|null|succeeded|0|null|null|null|1|1|0|s32|e32|beta test|0",
                "33|6|tell|{\"kind\":\"tell\",\"text\":\"go\"}|running|null|null|null|ccc333|0|0|0|s33|null|sorting|0"],
            Rows("SELECT id, use_id, started_by, input, status, exit_code, reason, result, commit_sha, test, working, restarts, started_at, ended_at, log, debug FROM script_runs ORDER BY id;"));
        Assert.Equal(["33|0|f0|71|Beta|Dev", "33|1|f1|72|Beta|Dev"], Rows("SELECT run_id, ordinal, fingerprint, deliverable, team, member FROM script_tells ORDER BY ordinal;"));
        // Saved values, a Test run's apart.
        Assert.Equal(["3|0|seen|[\"a.jpg\"]", "5|0|seen|[\"b.jpg\"]", "5|1|seen|[\"t.jpg\"]", "6|0|count|4"], Rows("SELECT use_id, test, name, value FROM script_saved ORDER BY use_id, test;"));
        // What is the member's stays the member's: its kind, its setting values, its triggers.
        Assert.Equal(["11|script|{\"threshold\":0.6}", "21|script|{\"threshold\":0.9}", "22|script|null"], Rows("SELECT id, kind, settings FROM members WHERE kind = 'script' ORDER BY id;"));
        Assert.Equal(["7|11|Every ten minutes", "8|22|Hourly"], Rows("SELECT id, member_id, name FROM triggers ORDER BY id;"));
        // What is the script's stays the script's: its chat and its breakpoints.
        Assert.Equal(["3|make it log more", "5|why does it fail", "5|fixed"], Rows("SELECT script_id, text FROM script_code_messages ORDER BY id;"));
        Assert.Equal(["3|main.js|4", "5|lib/a.js|2", "5|main.js|9"], Rows("SELECT script_id, path, line FROM script_breakpoints ORDER BY script_id, path;"));
        // The waiting folder fire is the use's, under the same id; the proposals are as they were, each a proposal of a new script.
        Assert.Equal("[{\"source\":\"trigger:8\"}]", Scalar("SELECT value FROM app_defaults WHERE key = 'scripts.folderQueue.6';"));
        Assert.Equal(["Sorter|created|6|new", "Mailer|open|null|new"], Rows("SELECT name, state, script_id, kind FROM script_proposals ORDER BY id;"));
        // Ids are never reused: a new script, use and run come after every one there ever was.
        Assert.Equal(["script_runs|40", "script_uses|9", "scripts|9"], Rows("SELECT name, seq FROM sqlite_sequence WHERE name IN ('scripts', 'script_uses', 'script_runs') ORDER BY name;"));
    }

    [Fact]
    public void TheStore_ReadsTheMigratedScripts_AndDeletingAMemberRemovesOnlyThatUse()
    {
        At0070();
        Seed();
        SchemaMigrator.Migrate(Cs);
        var (store, folders) = Scripts();
        ScriptFolderMove.Run(store, folders);

        // The key two teams had: the script made first keeps it, the other is named after its team.
        Assert.Equal([("logger", "Logger"), ("logger-beta", "Logger"), ("sorter", "Sorter")], store.List().OrderBy(s => s.Id).Select(s => (s.Key, s.Name)));
        Assert.All(store.List(), s => Assert.Null(s.Folder));
        var alpha = store.UsesOf(3).Single();
        Assert.Equal((3L, "Alpha Team", 11L, "Logger", 5, 3, "aaa111"), (alpha.Id, alpha.Team, alpha.MemberId, alpha.Member, alpha.TimeoutMin, alpha.MaxTells, alpha.SavedCommit));
        Assert.Equal(["Beta"], store.UsesOf(5).Select(u => u.Team));
        Assert.Equal(["logger-beta", "sorter"], store.UsesOfTeam(2).Select(u => u.Key));
        Assert.Equal(0.6, store.Settings(alpha.MemberId)["threshold"]!.GetValue<double>());
        Assert.Equal(44, store.FailureDecision(alpha.Id));
        Assert.Equal([31L, 30L], store.Runs(alpha.Id, 10).Select(r => r.Id));
        Assert.Equal(("alpha ran", "Alpha Team", 3L), (store.Run(30)!.Log, store.Run(30)!.Team, store.Run(30)!.ScriptId));
        Assert.Equal(2, store.TellsOf(33).Count);
        Assert.Equal([33L], store.RunningRuns().Select(r => r.Id));
        Assert.Equal([6L], store.UsesWithFolderQueue());
        Assert.Equal("[\"t.jpg\"]", store.SavedAll(5, test: true)["seen"]!.ToJsonString());
        Assert.Equal([new ScriptBreakpoint("lib/a.js", 2), new ScriptBreakpoint("main.js", 9)], store.Breakpoints(5));

        // New rows come after every id there was, so nothing old is taken for something new.
        var added = store.Add("fresh", "Fresh", "");
        Assert.Equal(10, added.Id);
        using (var c = Open()) Exec(c, "INSERT INTO members (id, team_id, name, role, created_at) VALUES (12, 1, 'Fresh', 'member', 'now');");
        Assert.Equal(10, store.Enable(added.Id, 1, 12).Id);
        Assert.Equal(41, store.StartRun(10, "person", null, null, test: false, working: true));

        // Removing a team's member for a script removes that use with its runs and saved values; the script and its chat stay.
        using (var c = Open()) Exec(c, "PRAGMA foreign_keys=ON; DELETE FROM members WHERE id = 21;");
        Assert.Empty(store.UsesOf(5));
        Assert.NotNull(store.Get(5));
        Assert.Null(store.Run(32));
        Assert.Empty(store.SavedAll(5, test: false));
        Assert.Equal("2", Scalar("SELECT COUNT(*) FROM script_code_messages WHERE script_id = 5;"));
        Assert.Equal([31L, 30L], store.Runs(alpha.Id, 10).Select(r => r.Id));
    }

    [Fact]
    public void AtTheAppsStart_EachFolderMovesToItsKey_WithWhatItsConciergeKept_Once()
    {
        At0070();
        Seed();
        SchemaMigrator.Migrate(Cs);
        var (store, folders) = Scripts();

        var (moved, left) = ScriptFolderMove.Run(store, folders);
        Assert.Equal((3, 0), (moved, left.Count));
        Assert.Equal("// alpha's logger\n", folders.Read("logger", "main.js"));
        Assert.Equal("// beta's logger\n", folders.Read("logger-beta", "main.js"));
        Assert.Equal("// sorter\n", folders.Read("sorter", "main.js"));
        Assert.True(folders.Exists("logger-beta")); // its .git came with it
        Assert.Equal("// before the turn\n", File.ReadAllText(Path.Combine(folders.CodeFolderOf("logger-beta"), "undo", "main.js")));
        Assert.Equal(Path.Combine(Root, ".code", "logger-beta"), folders.CodeFolderOf("logger-beta"));
        // The teams' folders are gone, and nothing else is in the scripts' folder.
        Assert.Equal([".code", "logger", "logger-beta", "sorter"], Directory.GetFileSystemEntries(Root).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(["logger-beta"], Directory.GetFileSystemEntries(Path.Combine(Root, ".code")).Select(Path.GetFileName));

        // The next start has nothing to do.
        Assert.Equal((0, 0), (ScriptFolderMove.Run(store, folders).Moved, ScriptFolderMove.Run(store, folders).Left.Count));
    }

    [Fact]
    public void AFolderThatCannotBeMoved_StaysWhereItWas_IsReadFromThere_AndMovesAtALaterStart()
    {
        At0070();
        Seed();
        SchemaMigrator.Migrate(Cs);
        var (store, folders) = Scripts();
        // Something already sits where the sorter's folder would go.
        var inTheWay = Path.Combine(Root, "sorter");
        Directory.CreateDirectory(inTheWay);
        File.WriteAllText(Path.Combine(inTheWay, "someone-elses.txt"), "x");

        var (moved, left) = ScriptFolderMove.Run(store, folders);
        Assert.Equal(2, moved);
        Assert.Equal("sorter", Assert.Single(left).Script.Key);
        Assert.Contains("already a folder sorter", left[0].Reason);
        Assert.Equal("2/sorter", store.Find("sorter")!.Folder);
        // The app reads it from where it is: its files, and the folder a run exports from.
        Assert.Equal(Path.Combine(Root, "2", "sorter"), folders.FolderOf("sorter"));
        Assert.Equal("// sorter\n", folders.Read("sorter", "main.js"));
        Assert.True(folders.Exists("sorter"));
        Assert.Equal(Path.Combine(Root, ".code", "2", "sorter"), folders.CodeFolderOf("sorter"));
        folders.Write("sorter", "notes.md", "still editable\n");
        Assert.True(File.Exists(Path.Combine(Root, "2", "sorter", "notes.md")));
        // The others moved.
        Assert.Equal("// beta's logger\n", folders.Read("logger-beta", "main.js"));

        // Once the place is free, the next start moves it.
        Directory.Delete(inTheWay, recursive: true);
        var again = new ScriptFolders(Root, new HostGit(Path.Combine(_dir, "gitconfig-empty")));
        Assert.Equal((1, 0), (ScriptFolderMove.Run(store, again).Moved, store.NotYetMoved().Count));
        Assert.Equal(Path.Combine(Root, "sorter"), again.FolderOf("sorter"));
        Assert.Equal("still editable\n", again.Read("sorter", "notes.md"));
        Assert.False(Directory.Exists(Path.Combine(Root, "2")));
    }

    [Fact]
    public void AScriptWhoseKeyIsItsTeamsNumber_AndOneWhoseFolderIsGone_AreHandled()
    {
        At0070();
        using (var c = Open())
            Exec(c, """
                INSERT INTO teams (id, name, created_at) VALUES (2, 'Two', 'now'), (3, 'Three', 'now');
                INSERT INTO members (id, team_id, name, role, created_at, kind) VALUES (5, 2, 'Two', 'member', 'now', 'script'), (6, 3, 'Gone', 'member', 'now', 'script'), (7, 3, 'Two', 'member', 'now', 'script');
                INSERT INTO scripts (id, team_id, key, name, member_id, created_at, updated_at) VALUES (1, 2, '2', 'Two', 5, 'c', 'u'), (2, 3, 'gone', 'Gone', 6, 'c', 'u'), (3, 3, '2', 'Two', 7, 'c', 'u');
                """);
        OldFolder(2, "2", "// two\n");
        OldFolder(3, "2", "// three's two\n");
        SchemaMigrator.Migrate(Cs);
        var (store, folders) = Scripts();

        var (moved, left) = ScriptFolderMove.Run(store, folders);
        Assert.Equal((3, 0), (moved, left.Count));
        Assert.Equal(["2", "gone", "2-three"], store.List().OrderBy(s => s.Id).Select(s => s.Key));
        // The folder that lay inside the place it moves to (2/2 to 2).
        Assert.Equal("// two\n", folders.Read("2", "main.js"));
        Assert.Equal("// three's two\n", folders.Read("2-three", "main.js"));
        Assert.False(folders.Exists("gone")); // nothing to move: it is recorded as moved and reads as a script with no files
        Assert.Equal(["2", "2-three"], Directory.GetFileSystemEntries(Root).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AKeyThatIsTakenTwice_GetsANumber_AndALongOneIsCut()
    {
        At0070();
        var longKey = new string('k', 63);
        using (var c = Open())
            Exec(c, $"""
                INSERT INTO teams (id, name, created_at) VALUES (1, 'Ops', 'now'), (2, 'QA & Release', 'now'), (3, '!!!', 'now');
                INSERT INTO members (id, team_id, name, role, created_at, kind) VALUES (1, 1, 'A', 'member', 'now', 'script'), (2, 1, 'B', 'member', 'now', 'script'),
                    (3, 2, 'A', 'member', 'now', 'script'), (4, 2, 'L', 'member', 'now', 'script'), (5, 1, 'L', 'member', 'now', 'script'), (6, 3, 'A', 'member', 'now', 'script');
                INSERT INTO scripts (id, team_id, key, name, member_id, created_at, updated_at) VALUES
                    (1, 1, 'build', 'Build', 1, 'c', 'u'), (2, 1, 'build-qa-release', 'Other', 2, 'c', 'u'), (3, 2, 'build', 'Build', 3, 'c', 'u'),
                    (4, 1, '{longKey}', 'Long', 5, 'c', 'u'), (5, 2, '{longKey}', 'Long', 4, 'c', 'u'), (6, 3, 'build', 'Build', 6, 'c', 'u');
                """);
        SchemaMigrator.Migrate(Cs);
        var (store, folders) = Scripts();
        ScriptFolderMove.Run(store, folders);

        var keys = store.List().OrderBy(s => s.Id).Select(s => s.Key).ToList();
        Assert.Equal("build", keys[0]);
        Assert.Equal("build-qa-release", keys[1]);
        Assert.Equal("build-qa-release-2", keys[2]); // '<key>-<team slug>' was taken by another script
        Assert.Equal(longKey, keys[3]);
        Assert.Equal(new string('k', 63 - "-qa-release".Length) + "-qa-release", keys[4]);
        Assert.Equal("build-script", keys[5]); // a team name with no letter or digit in it
        Assert.All(keys, k => Assert.True(ScriptFolders.IsKey(k)));
        Assert.Equal(keys.Count, keys.Distinct().Count());
    }
}
