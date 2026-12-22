using System.Globalization;
using System.IO.Compression;
using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Scripts;
using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Policy;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// A team's scripts, backlog and goals travel with it: found again after a normal import and after a copy, the original's own
/// untouched, and a file from before they were carried says so. Fakes only: temp databases and a fake git.
/// </summary>
public class TeamCarryScriptsBacklogGoalsTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-carry-").FullName;
    private readonly List<IDisposable> _later = [];

    public void Dispose()
    {
        for (var i = _later.Count - 1; i >= 0; i--) _later[i].Dispose();
        try { TestFiles.DeleteTree(_dir); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class Disposer(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    private sealed class FakeBundler : ITeamRepoBundler
    {
        public bool FailOnRestore { get; set; }
        public Action? OnRestore { get; set; }

        public RepoBundleInfo Bundle(string repoPath, string bundleFile)
        {
            File.WriteAllText(bundleFile, "bundle of " + repoPath);
            return new RepoBundleInfo(new Dictionary<string, string> { ["main"] = "abc123" }, null);
        }

        public void Restore(string bundleFile, string destPath, string? fromPart, string? toPart)
        {
            OnRestore?.Invoke();
            if (FailOnRestore) throw new IOException("the repository could not be restored");
            Directory.CreateDirectory(destPath);
            File.WriteAllText(Path.Combine(destPath, "restored.txt"), File.ReadAllText(bundleFile));
        }
    }

    private sealed class FakeScripts : IScriptFolderMaker
    {
        public List<(string Folder, bool Save)> Made { get; } = [];

        public string? Make(string folder, bool save, CancellationToken ct)
        {
            Made.Add((folder, save));
            Directory.CreateDirectory(Path.Combine(folder, ".git"));
            return save ? "c0ffee" + Made.Count.ToString(CultureInfo.InvariantCulture) : null;
        }
    }

    private sealed class Pc(string root, TempDb db, BusEngine engine, FakeBundler git, FakeScripts scripts)
    {
        public string Root => root;
        public TempDb Db => db;
        public BusEngine Engine => engine;
        public FakeBundler Git => git;
        public FakeScripts Scripts => scripts;
        public ScriptStore Store => new(db.ConnectionString);
        public long TeamId { get; set; }

        public long Scalar(string sql, params (string, object?)[] args)
        {
            using var c = Yawble.Core.Storage.Db.Open(db.ConnectionString);
            return c.ScalarLong(sql, args);
        }

        public string? Text(string sql, params (string, object?)[] args)
        {
            using var c = Yawble.Core.Storage.Db.Open(db.ConnectionString);
            return c.ScalarString(sql, args);
        }

        public void Exec(string sql, params (string, object?)[] args)
        {
            using var c = Yawble.Core.Storage.Db.Open(db.ConnectionString);
            c.Exec(sql, args);
        }

        public string ScriptFolder(string key) => Path.Combine(root, "data", "scripts", key);
    }

    private async Task<Pc> NewPc(string name)
    {
        var root = Path.Combine(_dir, name);
        Directory.CreateDirectory(root);
        var db = new TempDb();
        var git = new FakeBundler();
        var scripts = new FakeScripts();
        var engine = new BusEngine(new BusStore(db.ConnectionString) { AppDataRoot = root }, new ScriptedRunner(),
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false })
        { DrainPoll = TimeSpan.FromMilliseconds(10), TeamBundler = git, ScriptFolderMaker = scripts };
        await engine.StartAsync(Ct);
        _later.Add(db);
        _later.Add(new Disposer(() => engine.DisposeAsync().AsTask().GetAwaiter().GetResult()));
        return new Pc(root, db, engine, git, scripts);
    }

    private const string Now = "2026-12-01T00:00:00Z";

    /// <summary>
    /// A computer with Alpha: a member, a deliverable under the goal "Growth", a script "sorter" with files, limits, a saved value and a
    /// run, and three backlog items (one of them started a deliverable of Alpha, one points at another team); and a backlog item of
    /// another team. Returns the computer and the deliverable's number.
    /// </summary>
    private async Task<(Pc Pc, long Deliverable)> ComputerWithAlpha()
    {
        var pc = await NewPc("home");
        pc.TeamId = await pc.Engine.CreateTeamAsync("Alpha", ct: Ct);
        var other = await pc.Engine.CreateTeamAsync("Other", ct: Ct);
        var ada = await pc.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        await pc.Engine.PersonTellAsync("Alpha", "Ada", "please start", ct: Ct);
        var deliverable = pc.Scalar("SELECT id FROM deliverable_heads WHERE team_id = $t ORDER BY id LIMIT 1;", ("$t", pc.TeamId));
        Assert.NotEqual(0, deliverable);

        pc.Exec("INSERT INTO goals (name, description, created_at, updated_at) VALUES ('Growth', 'more users', $n, $n);", ("$n", Now));
        pc.Exec("INSERT INTO deliverable_goals (deliverable, goal_id, set_at) VALUES ($d, (SELECT id FROM goals WHERE name = 'Growth'), $n);", ("$d", deliverable), ("$n", Now));

        var store = pc.Store;
        var script = store.Add("sorter", "Sorter", "Sorts the inbox.");
        var memberId = pc.Scalar("SELECT id FROM members WHERE team_id = $t AND name = 'Ada';", ("$t", pc.TeamId));
        var use = store.Enable(script.Id, pc.TeamId, memberId);
        store.Limits(use.Id, 15, 7);
        store.SavedSet(use.Id, "seen", JsonValue.Create(42), false);
        store.Saved(script.Id, "deadbeef");
        var folder = pc.ScriptFolder("sorter");
        Directory.CreateDirectory(Path.Combine(folder, "lib"));
        Directory.CreateDirectory(Path.Combine(folder, ".git"));
        File.WriteAllText(Path.Combine(folder, "main.js"), "console.log('sort');");
        File.WriteAllText(Path.Combine(folder, "lib", "pipes.js"), "// pipes");
        File.WriteAllText(Path.Combine(folder, ".git", "HEAD"), "ref: refs/heads/main");
        var run = store.StartRun(use.Id, "person", null, "deadbeef", false, false);
        store.EndRun(run, ScriptRunStatus.Succeeded, 0, null);

        pc.Exec("""
            INSERT INTO backlog_items (team, team_id, title, body, state, position, created_at, updated_at, type, dispatched_team, dispatched_team_id, dispatched_deliverable, dispatched_at)
            VALUES ('Alpha', $t, 'Plain item', 'a body', 'pending', 1, $n, $n, 'Other', NULL, NULL, NULL, NULL),
                   ('Alpha', $t, 'Started item', '', 'declared', 2, $n, $n, 'Other', 'Alpha', $t, $d, $n),
                   ('Alpha', $t, 'Sent elsewhere', '', 'declared', 3, $n, $n, 'Other', 'Other', $o, 99999, $n),
                   ('Other', $o, 'Not ours', '', 'pending', 4, $n, $n, 'Other', NULL, NULL, NULL, NULL);
            """, ("$t", pc.TeamId), ("$o", other), ("$d", deliverable), ("$n", Now));
        return (pc, deliverable);
    }

    /// <summary>Gives the team a repository, so an import restores one (and a fake can fail or cancel there).</summary>
    private static void WithRepository(Pc pc)
    {
        var root = Path.Combine(pc.Root, "teams", pc.Text("SELECT folder FROM teams WHERE id = $t;", ("$t", pc.TeamId))!, "repo");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "code.txt"), "code");
        pc.Exec("INSERT INTO team_repos (team_id, path, managed, base_branch, created_at) VALUES ($t, 'repo', 1, 'main', 't');", ("$t", pc.TeamId));
    }

    private static async Task<string> ExportOf(Pc pc, string name, ExportOptions? options = null)
    {
        var file = Path.Combine(Path.GetDirectoryName(pc.Root)!, name + ".yawble-team");
        await pc.Engine.ExportTeamAsync(pc.TeamId, file, Ct, options ?? ExportOptions.Everything);
        return file;
    }

    private static string RowsOf(Pc pc, string sql) => string.Join(";", ColumnOf(pc, sql));

    private static List<string> ColumnOf(Pc pc, string sql)
    {
        using var c = Yawble.Core.Storage.Db.Open(pc.Db.ConnectionString);
        return c.Query(sql, r =>
        {
            var parts = new string[r.FieldCount];
            for (var i = 0; i < parts.Length; i++) parts[i] = r.IsDBNull(i) ? "<null>" : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture)!;
            return string.Join("|", parts);
        }).ToList();
    }

    private const string OriginalRows = """
        SELECT 'script', id, key, name, description, saved_commit, folder FROM scripts
        UNION ALL SELECT 'use', id, script_id, team_id, member_id, timeout_min, max_tells FROM script_uses
        UNION ALL SELECT 'saved', use_id, name, value, test, NULL, NULL FROM script_saved
        UNION ALL SELECT 'item', id, team_id, title, state, dispatched_team_id, dispatched_deliverable FROM backlog_items
        UNION ALL SELECT 'goal', id, name, description, created_at, updated_at, NULL FROM goals
        UNION ALL SELECT 'dg', deliverable, goal_id, set_at, NULL, NULL, NULL FROM deliverable_goals
        ORDER BY 1, 2, 3;
        """;

    // ------------------------------------------------------------------ a normal import

    [Fact]
    public async Task ATeamsScript_Backlog_AndGoal_AreFoundAgainAfterANormalImport()
    {
        var (home, deliverable) = await ComputerWithAlpha();
        var file = await ExportOf(home, "alpha");
        var other = await NewPc("other");

        var result = await other.Engine.ImportTeamAsync(file, null, Ct);

        // The script, with its files (never its .git), its use, limits and saved value.
        var script = Assert.Single(other.Store.List());
        Assert.Equal(("sorter", "Sorter", "Sorts the inbox."), (script.Key, script.Name, script.Description));
        Assert.Equal("c0ffee1", script.SavedCommit);
        Assert.Null(script.Folder);
        Assert.Equal("console.log('sort');", File.ReadAllText(Path.Combine(other.ScriptFolder("sorter"), "main.js")));
        Assert.Equal("// pipes", File.ReadAllText(Path.Combine(other.ScriptFolder("sorter"), "lib", "pipes.js")));
        Assert.False(File.Exists(Path.Combine(other.ScriptFolder("sorter"), ".git", "HEAD")));
        Assert.Equal((other.ScriptFolder("sorter"), true), Assert.Single(other.Scripts.Made));
        var use = Assert.Single(other.Store.UsesOfTeam(result.TeamId));
        Assert.Equal(script.Id, use.ScriptId);
        Assert.Equal((15, 7), (use.TimeoutMin, use.MaxTells));
        Assert.Equal(42, other.Store.SavedAll(use.Id, false)["seen"]!.GetValue<int>());
        // A file that carries everything holds the run history too.
        Assert.Equal(1, other.Scalar("SELECT count(*) FROM script_runs WHERE use_id = $u;", ("$u", use.Id)));
        // The member of the use is the team's.
        Assert.Equal(result.TeamId, other.Scalar("SELECT team_id FROM members WHERE id = $m;", ("$m", use.MemberId)));

        // The team's three backlog items, not the other team's, with new ids; what they point at that the file lacks is cleared.
        Assert.Equal(["Plain item", "Sent elsewhere", "Started item"], ColumnOf(other, $"SELECT title FROM backlog_items WHERE team_id = {result.TeamId} ORDER BY title;"));
        Assert.Equal(3, other.Scalar("SELECT count(*) FROM backlog_items;"));
        Assert.Equal("Alpha", other.Text("SELECT team FROM backlog_items WHERE title = 'Plain item';"));
        var started = ColumnOf(other, "SELECT dispatched_team_id, dispatched_deliverable, dispatched_team FROM backlog_items WHERE title = 'Started item';").Single().Split('|');
        Assert.Equal(result.TeamId.ToString(CultureInfo.InvariantCulture), started[0]);
        Assert.Equal("Alpha", started[2]);
        Assert.Equal(1, other.Scalar("SELECT count(*) FROM deliverable_heads WHERE id = $d AND team_id = $t;", ("$d", long.Parse(started[1], CultureInfo.InvariantCulture)), ("$t", result.TeamId)));
        Assert.Equal("<null>|<null>|<null>", ColumnOf(other, "SELECT dispatched_team_id, dispatched_deliverable, dispatched_team FROM backlog_items WHERE title = 'Sent elsewhere';").Single());

        // The goal is made and the deliverable is under it.
        Assert.Equal("Growth|more users", ColumnOf(other, "SELECT name, description FROM goals;").Single());
        Assert.Equal(1, other.Scalar("SELECT count(*) FROM deliverable_goals dg JOIN deliverable_heads h ON h.id = dg.deliverable WHERE h.team_id = $t;", ("$t", result.TeamId)));
        Assert.Equal(0, other.Scalar("SELECT count(*) FROM pragma_foreign_key_check;"));
        _ = deliverable;
    }

    [Fact]
    public async Task AScriptWhoseKeyIsTakenHere_GetsAFreeKey_AndEditingOrDeletingItTouchesNoOtherTeamsScript()
    {
        var (home, _) = await ComputerWithAlpha();
        var file = await ExportOf(home, "alpha");
        var other = await NewPc("other");
        var beta = await other.Engine.CreateTeamAsync("Beta", ct: Ct);
        var betaMember = await other.Engine.AddMemberAsync("Beta", "Bo", ct: Ct);
        var existing = other.Store.Add("sorter", "Beta's sorter", "");
        other.Store.Enable(existing.Id, beta, betaMember.Id);
        Directory.CreateDirectory(other.ScriptFolder("sorter"));
        File.WriteAllText(Path.Combine(other.ScriptFolder("sorter"), "main.js"), "beta's own");

        var result = await other.Engine.ImportTeamAsync(file, null, Ct);

        Assert.Equal(["sorter", "sorter-2"], other.Store.List().Select(s => s.Key).Order(StringComparer.Ordinal));
        var mine = other.Store.UsesOfTeam(result.TeamId).Single();
        Assert.Equal("sorter-2", other.Store.Get(mine.ScriptId)!.Key);
        Assert.Equal("console.log('sort');", File.ReadAllText(Path.Combine(other.ScriptFolder("sorter-2"), "main.js")));
        Assert.Equal("beta's own", File.ReadAllText(Path.Combine(other.ScriptFolder("sorter"), "main.js")));
        other.Store.Describe(mine.ScriptId, "Renamed", "changed");
        Assert.Equal("Beta's sorter", other.Store.Get(existing.Id)!.Name);
        other.Store.Delete(mine.ScriptId);
        Assert.Equal("Beta's sorter", other.Store.Get(existing.Id)!.Name);
        Assert.Single(other.Store.UsesOfTeam(beta));
    }

    // ------------------------------------------------------------------ a copy

    [Fact]
    public async Task ACopy_GetsItsOwnScript_Item_AndTheGoalIsLinkedNotAddedAgain_WhileTheOriginalsAreUnchanged()
    {
        var (pc, _) = await ComputerWithAlpha();
        var file = await ExportOf(pc, "alpha");
        var before = RowsOf(pc, OriginalRows);
        var filesBefore = string.Join(";", Directory.EnumerateFiles(pc.ScriptFolder("sorter"), "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal));

        var result = await pc.Engine.ImportTeamAsync(file, "Alpha copy", Ct, asCopy: true);

        Assert.Equal(["sorter", "sorter-2"], pc.Store.List().Select(s => s.Key).Order(StringComparer.Ordinal));
        var original = pc.Store.UsesOfTeam(pc.TeamId).Single();
        var copy = pc.Store.UsesOfTeam(result.TeamId).Single();
        Assert.NotEqual(original.ScriptId, copy.ScriptId);
        Assert.NotEqual(original.Id, copy.Id);
        Assert.Equal(("sorter", "sorter-2"), (pc.Store.Get(original.ScriptId)!.Key, pc.Store.Get(copy.ScriptId)!.Key));
        Assert.Equal(42, pc.Store.SavedAll(copy.Id, false)["seen"]!.GetValue<int>());
        Assert.Equal(1, pc.Scalar("SELECT count(*) FROM goals;"));
        Assert.Equal(2, pc.Scalar("SELECT count(*) FROM deliverable_goals;"));
        Assert.Equal(1, pc.Scalar("SELECT count(DISTINCT goal_id) FROM deliverable_goals;"));
        Assert.Equal(3, pc.Scalar("SELECT count(*) FROM backlog_items WHERE team_id = $t;", ("$t", result.TeamId)));
        Assert.Equal(3, pc.Scalar("SELECT count(*) FROM backlog_items WHERE team_id = $t;", ("$t", pc.TeamId)));
        Assert.Equal(0, pc.Scalar("SELECT count(*) FROM pragma_foreign_key_check;"));

        // The original's rows and files are as they were; the copy's rows are the only new ones.
        var after = RowsOf(pc, OriginalRows);
        foreach (var line in before.Split(';')) Assert.Contains(line, after.Split(';'));
        Assert.Equal(filesBefore, string.Join(";", Directory.EnumerateFiles(pc.ScriptFolder("sorter"), "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)));
        Assert.Equal("console.log('sort');", File.ReadAllText(Path.Combine(pc.ScriptFolder("sorter"), "main.js")));
        Assert.Equal("Started item", pc.Text("SELECT title FROM backlog_items WHERE team_id = $t AND dispatched_team_id = $t;", ("$t", pc.TeamId)));
    }

    [Fact]
    public async Task AnExistingGoal_OfTheSameName_InAnyLetterCase_IsLinkedAndNotChanged()
    {
        var (home, _) = await ComputerWithAlpha();
        var file = await ExportOf(home, "alpha");
        var other = await NewPc("other");
        other.Exec("INSERT INTO goals (name, description, created_at, updated_at) VALUES ('GROWTH', 'the target''s own words', 'old', 'old');");

        var result = await other.Engine.ImportTeamAsync(file, null, Ct);

        Assert.Equal(["GROWTH|the target's own words|old|old"], ColumnOf(other, "SELECT name, description, created_at, updated_at FROM goals;"));
        var goalId = other.Scalar("SELECT id FROM goals;");
        Assert.Equal(goalId, other.Scalar("SELECT dg.goal_id FROM deliverable_goals dg JOIN deliverable_heads h ON h.id = dg.deliverable WHERE h.team_id = $t;", ("$t", result.TeamId)));
    }

    // ------------------------------------------------------------------ what history comes with

    [Fact]
    public async Task ScriptRunHistory_ComesOnlyWithTheScriptRunsPart()
    {
        var (home, _) = await ComputerWithAlpha();
        var essentials = await ExportOf(home, "essentials", ExportOptions.Essentials);
        var withRuns = await ExportOf(home, "with-runs", TeamExportProfile.Parse(null, new JsonArray(new JsonObject { ["key"] = TeamExportProfile.ScriptRuns })));
        var a = await NewPc("a");
        var b = await NewPc("b");

        await a.Engine.ImportTeamAsync(essentials, null, Ct);
        await b.Engine.ImportTeamAsync(withRuns, null, Ct);

        Assert.Equal(0, a.Scalar("SELECT count(*) FROM script_runs;"));
        Assert.Equal(1, b.Scalar("SELECT count(*) FROM script_runs;"));
        // The script and its saved value are in the essentials file.
        Assert.Single(a.Store.List());
        Assert.Equal(1, a.Scalar("SELECT count(*) FROM script_saved;"));
    }

    // ------------------------------------------------------------------ failure

    [Fact]
    public async Task AFailedImport_LeavesNoScriptFolder_AndNoRow()
    {
        var (home, _) = await ComputerWithAlpha();
        WithRepository(home);
        var file = await ExportOf(home, "alpha");
        var other = await NewPc("other");
        other.Git.FailOnRestore = true;

        await Assert.ThrowsAnyAsync<Exception>(() => other.Engine.ImportTeamAsync(file, null, Ct));

        Assert.False(Directory.Exists(other.ScriptFolder("sorter")));
        Assert.Equal(0, other.Scalar("SELECT count(*) FROM scripts;"));
        Assert.Equal(0, other.Scalar("SELECT count(*) FROM teams;"));
    }

    [Fact]
    public async Task ACancelledImport_LeavesNoScriptFolder()
    {
        var (home, _) = await ComputerWithAlpha();
        WithRepository(home);
        var file = await ExportOf(home, "alpha");
        var other = await NewPc("other");
        using var cancel = new CancellationTokenSource();
        other.Git.OnRestore = () => cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => other.Engine.ImportTeamAsync(file, null, cancel.Token));

        Assert.False(Directory.Exists(other.ScriptFolder("sorter")));
        Assert.Equal(0, other.Scalar("SELECT count(*) FROM scripts;"));
    }

    [Fact]
    public async Task AScriptFile_ThatDoesNotMatchItsHash_RefusesTheFileBeforeAnythingIsWritten()
    {
        var (home, _) = await ComputerWithAlpha();
        var file = await ExportOf(home, "alpha");
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Update))
        {
            zip.GetEntry("scripts/sorter/main.js")!.Delete();
            using var w = new StreamWriter(zip.CreateEntry("scripts/sorter/main.js").Open());
            w.Write("console.log('changed');");
        }
        var other = await NewPc("other");

        var preview = await other.Engine.ImportPreviewAsync(file, null, Ct);
        var refusal = await Assert.ThrowsAsync<BusRefusal>(() => other.Engine.ImportTeamAsync(file, null, Ct));

        Assert.False(preview.CanImport);
        Assert.Equal("bad_file", refusal.Code);
        Assert.Contains("scripts/sorter/main.js", refusal.Message);
        Assert.False(Directory.Exists(other.ScriptFolder("sorter")));
        Assert.Equal(0, other.Scalar("SELECT count(*) FROM teams;"));
    }

    // ------------------------------------------------------------------ an older file

    [Fact]
    public async Task AFileFromBeforeThey_WereCarried_GivesANonBlockingOlderFileNote_AndStillImports()
    {
        var (home, _) = await ComputerWithAlpha();
        var current = await ExportOf(home, "alpha");
        var other = await NewPc("other");

        var fresh = await other.Engine.ImportPreviewAsync(current, null, Ct);
        Assert.DoesNotContain(fresh.Issues, i => i.Code == "older_file");

        var older = Path.Combine(_dir, "older.yawble-team");
        File.Copy(current, older);
        using (var zip = ZipFile.Open(older, ZipArchiveMode.Update))
        {
            var entry = zip.GetEntry("manifest.json")!;
            JsonObject manifest;
            using (var s = entry.Open()) manifest = JsonNode.Parse(s)!.AsObject();
            manifest.Remove("scripts");
            entry.Delete();
            using var w = new StreamWriter(zip.CreateEntry("manifest.json").Open());
            w.Write(manifest.ToJsonString());
        }

        var preview = await other.Engine.ImportPreviewAsync(older, null, Ct);

        var note = Assert.Single(preview.Issues, i => i.Code == "older_file");
        Assert.False(note.Blocking);
        Assert.True(preview.CanImport);
        Assert.Equal("This file was made before scripts, backlog and goals were carried. Export the team again to carry them.", note.Message);
        var result = await other.Engine.ImportTeamAsync(older, null, Ct);
        Assert.Equal(3, other.Scalar("SELECT count(*) FROM backlog_items WHERE team_id = $t;", ("$t", result.TeamId)));
    }
}
