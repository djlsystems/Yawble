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

        /// <summary>What the folder held (path to text) at the moment each version was made: the saved version.</summary>
        public List<Dictionary<string, string>> AtMake { get; } = [];

        public string? Make(string folder, bool save, CancellationToken ct)
        {
            Made.Add((folder, save));
            AtMake.Add(Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                .ToDictionary(f => Path.GetRelativePath(folder, f).Replace('\\', '/'), File.ReadAllText));
            Directory.CreateDirectory(Path.Combine(folder, ".git"));
            return save ? "c0ffee" + Made.Count.ToString(CultureInfo.InvariantCulture) : null;
        }
    }

    /// <summary>Reads a saved version from a table of its files; a script it has none for is read as its working files; one it is told to refuse cannot be read.</summary>
    private sealed class FakeVersions : IScriptVersionReader
    {
        public Dictionary<string, Dictionary<string, string>> Saved { get; } = [];
        public HashSet<string> Unreadable { get; } = [];
        public List<string> Targets { get; } = [];

        public bool TryExport(string scriptsRoot, string key, string folder, string commit, string to, CancellationToken ct)
        {
            Targets.Add(to);
            if (Unreadable.Contains(key)) return false;
            Directory.CreateDirectory(to);
            if (Saved.TryGetValue(key, out var files))
            {
                foreach (var (path, text) in files)
                {
                    var dest = Path.Combine(to, path.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    File.WriteAllText(dest, text);
                }
                return true;
            }
            var source = Path.Combine(scriptsRoot, folder);
            foreach (var f in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).Where(f => !Path.GetRelativePath(source, f).StartsWith(".git", StringComparison.Ordinal)))
            {
                var dest = Path.Combine(to, Path.GetRelativePath(source, f));
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(f, dest);
            }
            return true;
        }
    }

    private sealed class Pc(string root, TempDb db, BusEngine engine, FakeBundler git, FakeScripts scripts, FakeVersions versions)
    {
        public string Root => root;
        public TempDb Db => db;
        public BusEngine Engine => engine;
        public FakeBundler Git => git;
        public FakeScripts Scripts => scripts;
        public FakeVersions Versions => versions;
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

    /// <summary>A computer; with <paramref name="realGit"/> its scripts' folders and versions are made and read with the real git.</summary>
    private async Task<Pc> NewPc(string name, bool realGit = false)
    {
        var root = Path.Combine(_dir, name);
        Directory.CreateDirectory(root);
        var db = new TempDb();
        var git = new FakeBundler();
        var scripts = new FakeScripts();
        var versions = new FakeVersions();
        var engine = new BusEngine(new BusStore(db.ConnectionString) { AppDataRoot = root }, new ScriptedRunner(),
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false })
        { DrainPoll = TimeSpan.FromMilliseconds(10), TeamBundler = git, ScriptFolderMaker = realGit ? null : scripts, ScriptVersionReader = realGit ? null : versions };
        await engine.StartAsync(Ct);
        _later.Add(db);
        _later.Add(new Disposer(() => engine.DisposeAsync().AsTask().GetAwaiter().GetResult()));
        return new Pc(root, db, engine, git, scripts, versions);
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

    // ------------------------------------------------------------------ a script's saved version

    private async Task<Pc> ComputerWithTeam()
    {
        var pc = await NewPc("home");
        pc.TeamId = await pc.Engine.CreateTeamAsync("Alpha", ct: Ct);
        await pc.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        return pc;
    }

    private static void AddScript(Pc pc, string key, string? commit, Dictionary<string, string> working)
    {
        var script = pc.Store.Add(key, key, "");
        pc.Store.Enable(script.Id, pc.TeamId, pc.Scalar("SELECT id FROM members WHERE team_id = $t AND name = 'Ada';", ("$t", pc.TeamId)));
        if (commit is not null) pc.Store.Saved(script.Id, commit);
        foreach (var (path, text) in working)
        {
            var dest = Path.Combine(pc.ScriptFolder(key), path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.WriteAllText(dest, text);
        }
        Directory.CreateDirectory(Path.Combine(pc.ScriptFolder(key), ".git"));
    }

    private static JsonObject ManifestOf(string file)
    {
        using var zip = ZipFile.OpenRead(file);
        using var s = zip.GetEntry("manifest.json")!.Open();
        return JsonNode.Parse(s)!.AsObject();
    }

    private static Dictionary<string, string> WorkingFilesOf(string folder) =>
        Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Where(f => !Path.GetRelativePath(folder, f).StartsWith(".git", StringComparison.Ordinal))
            .ToDictionary(f => Path.GetRelativePath(folder, f).Replace('\\', '/'), File.ReadAllText);

    [Fact]
    public async Task AScriptWithUnsavedEdits_ImportsWithTheSavedTextAsItsSavedVersion_AndTheEditsAsUnsavedWorkingFiles()
    {
        var home = await ComputerWithTeam();
        AddScript(home, "sorter", "deadbeef", new() { ["main.js"] = "v2 edited", ["lib/new.js"] = "added" });
        home.Versions.Saved["sorter"] = new() { ["main.js"] = "v1 saved", ["lib/pipes.js"] = "// deleted since the save" };
        var file = await ExportOf(home, "alpha");
        var other = await NewPc("other");

        await other.Engine.ImportTeamAsync(file, null, Ct);

        // The version made is the saved text, the deleted file in it; the folder then holds the working files, the deleted one gone.
        Assert.Equal(new Dictionary<string, string> { ["main.js"] = "v1 saved", ["lib/pipes.js"] = "// deleted since the save" }, other.Scripts.AtMake.Single());
        Assert.Equal((other.ScriptFolder("sorter"), true), Assert.Single(other.Scripts.Made));
        Assert.Equal("c0ffee1", Assert.Single(other.Store.List()).SavedCommit);
        Assert.Equal(new Dictionary<string, string> { ["main.js"] = "v2 edited", ["lib/new.js"] = "added" }, WorkingFilesOf(other.ScriptFolder("sorter")));
        var entry = ManifestOf(file)["scripts"]!.AsArray().Single()!.AsObject();
        Assert.True(entry["saved"]!.GetValue<bool>());
        Assert.Equal(["main.js", "lib/pipes.js"], entry["files"]!.AsArray().Select(f => f!["path"]!.GetValue<string>()));
        Assert.Equal(["main.js", "lib/new.js"], entry["working"]!.AsArray().Select(f => f!["path"]!.GetValue<string>()));
        // The saved version was read into a folder that is always removed.
        Assert.All(home.Versions.Targets, t => Assert.False(Directory.Exists(t)));
    }

    [Fact]
    public async Task AScriptWhoseWorkingFilesAreItsSavedVersion_CarriesNoSeparateWorkingList()
    {
        var home = await ComputerWithTeam();
        AddScript(home, "sorter", "deadbeef", new() { ["main.js"] = "same" });
        var file = await ExportOf(home, "alpha");
        var other = await NewPc("other");

        await other.Engine.ImportTeamAsync(file, null, Ct);

        Assert.Null(ManifestOf(file)["scripts"]!.AsArray().Single()!["working"]);
        Assert.Equal(new Dictionary<string, string> { ["main.js"] = "same" }, other.Scripts.AtMake.Single());
        Assert.Equal("same", File.ReadAllText(Path.Combine(other.ScriptFolder("sorter"), "main.js")));
    }

    [Fact]
    public async Task ANeverSavedScript_CarriesItsWorkingFilesOnly_AndStaysUnsaved()
    {
        var home = await ComputerWithTeam();
        AddScript(home, "draft", null, new() { ["main.js"] = "draft text" });
        var file = await ExportOf(home, "alpha");
        var other = await NewPc("other");

        await other.Engine.ImportTeamAsync(file, null, Ct);

        var entry = ManifestOf(file)["scripts"]!.AsArray().Single()!.AsObject();
        Assert.False(entry["saved"]!.GetValue<bool>());
        Assert.Null(entry["working"]);
        Assert.Empty(home.Versions.Targets);
        Assert.Equal((other.ScriptFolder("draft"), false), Assert.Single(other.Scripts.Made));
        Assert.Null(Assert.Single(other.Store.List()).SavedCommit);
        Assert.Equal("draft text", File.ReadAllText(Path.Combine(other.ScriptFolder("draft"), "main.js")));
    }

    [Fact]
    public async Task AnUnreadableSavedVersion_IsNotPassedOffAsSaved_AndTheManifestSaysSo()
    {
        var home = await ComputerWithTeam();
        AddScript(home, "sorter", "deadbeef", new() { ["main.js"] = "working text" });
        home.Versions.Unreadable.Add("sorter");
        var file = await ExportOf(home, "alpha");
        var other = await NewPc("other");

        await other.Engine.ImportTeamAsync(file, null, Ct);

        var manifest = ManifestOf(file);
        Assert.False(manifest["scripts"]!.AsArray().Single()!["saved"]!.GetValue<bool>());
        var excluded = Assert.Single(manifest["excluded"]!.AsArray(), e => e!["path"]!.GetValue<string>() == "scripts/sorter")!;
        Assert.Contains("saved version could not be read", excluded["why"]!.GetValue<string>());
        Assert.Equal((other.ScriptFolder("sorter"), false), Assert.Single(other.Scripts.Made));
        Assert.Null(Assert.Single(other.Store.List()).SavedCommit);
        Assert.Equal("working text", File.ReadAllText(Path.Combine(other.ScriptFolder("sorter"), "main.js")));
    }

    [Fact]
    public async Task ASignInFile_IsLeftOutOfBothTheSavedAndTheWorkingFiles()
    {
        var home = await ComputerWithTeam();
        AddScript(home, "sorter", "deadbeef", new() { ["main.js"] = "v2", ["token.json"] = "TOKEN=working" });
        home.Versions.Saved["sorter"] = new() { ["main.js"] = "v1", ["token.json"] = "TOKEN=saved" };
        var file = await ExportOf(home, "alpha");

        using var zip = ZipFile.OpenRead(file);
        Assert.DoesNotContain(zip.Entries, e => e.FullName.EndsWith("token.json", StringComparison.Ordinal));
        Assert.Single(ManifestOf(file)["excluded"]!.AsArray(), e => e!["path"]!.GetValue<string>() == "scripts/sorter/token.json");
    }

    [Fact]
    public async Task WithTheRealGit_AScriptWithUnsavedEditsAndAFileDeletedSinceTheSave_ComesBackAsSavedPlusUnsaved()
    {
        var home = await NewPc("home", realGit: true);
        home.TeamId = await home.Engine.CreateTeamAsync("Alpha", ct: Ct);
        await home.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        var script = home.Store.Add("real", "Real", "");
        home.Store.Enable(script.Id, home.TeamId, home.Scalar("SELECT id FROM members WHERE team_id = $t AND name = 'Ada';", ("$t", home.TeamId)));
        var folder = home.ScriptFolder("real");
        Directory.CreateDirectory(Path.Combine(folder, "lib"));
        File.WriteAllText(Path.Combine(folder, "main.js"), "v1");
        File.WriteAllText(Path.Combine(folder, "lib", "gone.js"), "deleted later");
        var commit = new GitScriptFolderMaker(home.Root).Make(folder, true, Ct)!;
        home.Store.Saved(script.Id, commit);
        File.WriteAllText(Path.Combine(folder, "main.js"), "v2 unsaved");
        File.Delete(Path.Combine(folder, "lib", "gone.js"));
        File.WriteAllText(Path.Combine(folder, "added.js"), "new");
        var file = await ExportOf(home, "alpha");
        var other = await NewPc("other", realGit: true);

        await other.Engine.ImportTeamAsync(file, null, Ct);

        var imported = other.ScriptFolder("real");
        var git = new HostGit(Path.Combine(other.Root, "data", "git", "empty.gitconfig"));
        var saved = Assert.Single(other.Store.List()).SavedCommit!;
        Assert.Equal("v1", (await git.TryRunAsync(imported, ["show", saved + ":main.js"], Ct)).Stdout);
        Assert.Equal("deleted later", (await git.TryRunAsync(imported, ["show", saved + ":lib/gone.js"], Ct)).Stdout);
        Assert.Equal(new Dictionary<string, string> { ["main.js"] = "v2 unsaved", ["added.js"] = "new" }, WorkingFilesOf(imported));
        var status = (await git.TryRunAsync(imported, ["status", "--porcelain"], Ct)).Stdout;
        Assert.Contains("main.js", status);
        Assert.Contains("gone.js", status);
        Assert.Contains("added.js", status);
    }

    // ------------------------------------------------------------------ the files attached to backlog items

    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 1, 2, 3];

    /// <summary>Attaches two files to the item titled <paramref name="title"/>, in the order notes.txt then a.png; returns its label.</summary>
    private static string Attach(Pc pc, string title)
    {
        var label = Yawble.Core.Board.BoardStore.Label(pc.Scalar("SELECT id FROM backlog_items WHERE title = $t;", ("$t", title)));
        var dir = Path.Combine(pc.Root, "data", "backlog", label);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "notes.txt"), "the notes");
        File.WriteAllBytes(Path.Combine(dir, "a.png"), Png);
        File.WriteAllLines(Path.Combine(dir, ".order"), ["notes.txt", "a.png"]);
        return label;
    }

    private static string AttachmentsOf(Pc pc, string title)
    {
        var dir = Path.Combine(pc.Root, "data", "backlog", Yawble.Core.Board.BoardStore.Label(pc.Scalar("SELECT id FROM backlog_items WHERE title = $t;", ("$t", title))));
        return Directory.Exists(dir) ? string.Join(";", Directory.EnumerateFiles(dir).Order(StringComparer.Ordinal).Select(f => Path.GetFileName(f) + "=" + Convert.ToHexString(File.ReadAllBytes(f)))) : "";
    }

    /// <summary>A computer that already has backlog items, so an imported item's id is moved.</summary>
    private async Task<Pc> ComputerWithItems(string name)
    {
        var pc = await NewPc(name);
        pc.TeamId = await pc.Engine.CreateTeamAsync("Beta", ct: Ct);
        for (var i = 1; i <= 5; i++)
            pc.Exec("INSERT INTO backlog_items (team, team_id, title, body, state, position, created_at, updated_at, type) VALUES ('Beta', $t, $title, '', 'pending', $p, $n, $n, 'Other');",
                ("$t", pc.TeamId), ("$title", "Beta " + i.ToString(CultureInfo.InvariantCulture)), ("$p", 100 + i), ("$n", Now));
        return pc;
    }

    [Fact]
    public async Task AnItemsAttachments_AreFoundUnderItsNewLabel_WithTheirOrder_AndOnlyForTheItemsCarried()
    {
        var (home, _) = await ComputerWithAlpha();
        var oldLabel = Attach(home, "Plain item");
        Attach(home, "Not ours");
        var file = await ExportOf(home, "alpha");
        var other = await ComputerWithItems("other");

        var result = await other.Engine.ImportTeamAsync(file, null, Ct);

        var newLabel = Yawble.Core.Board.BoardStore.Label(other.Scalar("SELECT id FROM backlog_items WHERE title = 'Plain item' AND team_id = $t;", ("$t", result.TeamId)));
        Assert.NotEqual(oldLabel, newLabel);
        var dir = Path.Combine(other.Root, "data", "backlog", newLabel);
        Assert.Equal("the notes", File.ReadAllText(Path.Combine(dir, "notes.txt")));
        Assert.Equal(Png, File.ReadAllBytes(Path.Combine(dir, "a.png")));
        Assert.Equal(["notes.txt", "a.png"], File.ReadAllLines(Path.Combine(dir, ".order")));
        Assert.Equal(["notes.txt", "a.png"], Yawble.Core.Board.BacklogFiles.List(Path.Combine(other.Root, "data"), newLabel).Select(f => f.Name));
        // Only the carried item's folder came: the other team's item has none, nor does any other label.
        Assert.Equal([newLabel], Directory.EnumerateDirectories(Path.Combine(other.Root, "data", "backlog")).Select(Path.GetFileName));
    }

    [Fact]
    public async Task ASignInAttachment_IsNeverCarried_AndIsNamedOnceAsExcluded_WhileTheOthersArrive()
    {
        var (home, _) = await ComputerWithAlpha();
        var oldLabel = Attach(home, "Plain item");
        var oldDir = Path.Combine(home.Root, "data", "backlog", oldLabel);
        File.WriteAllText(Path.Combine(oldDir, "server.pem"), "PRIVATE");
        File.WriteAllLines(Path.Combine(oldDir, ".order"), ["notes.txt", "server.pem", "a.png"]);
        var file = await ExportOf(home, "alpha");
        var other = await ComputerWithItems("other");

        var result = await other.Engine.ImportTeamAsync(file, null, Ct);

        using (var zip = ZipFile.OpenRead(file))
            Assert.DoesNotContain(zip.Entries, e => e.FullName.Contains("server.pem", StringComparison.Ordinal));
        var excluded = Assert.Single(ManifestOf(file)["excluded"]!.AsArray(), e => e!["path"]!.GetValue<string>().EndsWith("server.pem", StringComparison.Ordinal))!;
        Assert.Equal($"backlog/{oldLabel}/server.pem", excluded["path"]!.GetValue<string>());
        Assert.Equal("sign-in or secret", excluded["why"]!.GetValue<string>());
        var newLabel = Yawble.Core.Board.BoardStore.Label(other.Scalar("SELECT id FROM backlog_items WHERE title = 'Plain item' AND team_id = $t;", ("$t", result.TeamId)));
        var dir = Path.Combine(other.Root, "data", "backlog", newLabel);
        Assert.False(File.Exists(Path.Combine(dir, "server.pem")));
        Assert.Equal(["notes.txt", "a.png"], File.ReadAllLines(Path.Combine(dir, ".order")));
        Assert.Equal(["notes.txt", "a.png"], Yawble.Core.Board.BacklogFiles.List(Path.Combine(other.Root, "data"), newLabel).Select(f => f.Name));
    }

    [Fact]
    public async Task AnItemWhoseOnlyAttachmentIsASignIn_ImportsWithNoFolderForIt()
    {
        var (home, _) = await ComputerWithAlpha();
        var label = Yawble.Core.Board.BoardStore.Label(home.Scalar("SELECT id FROM backlog_items WHERE title = 'Plain item';"));
        var oldDir = Path.Combine(home.Root, "data", "backlog", label);
        Directory.CreateDirectory(oldDir);
        File.WriteAllText(Path.Combine(oldDir, "credentials.json"), "{}");
        File.WriteAllLines(Path.Combine(oldDir, ".order"), ["credentials.json"]);
        var file = await ExportOf(home, "alpha");
        var other = await ComputerWithItems("other");

        var result = await other.Engine.ImportTeamAsync(file, null, Ct);

        using (var zip = ZipFile.OpenRead(file))
            Assert.DoesNotContain(zip.Entries, e => e.FullName.StartsWith("backlog/", StringComparison.Ordinal));
        Assert.Single(ManifestOf(file)["excluded"]!.AsArray(), e => e!["path"]!.GetValue<string>() == $"backlog/{label}/credentials.json");
        Assert.False(Directory.Exists(Path.Combine(other.Root, "data", "backlog")));
        Assert.Equal(3, other.Scalar("SELECT count(*) FROM backlog_items WHERE team_id = $t;", ("$t", result.TeamId)));
    }

    [Fact]
    public async Task ACopy_GetsItsAttachmentsUnderItsOwnLabel_AndTheOriginalsFileIsUnchanged()
    {
        var (pc, _) = await ComputerWithAlpha();
        var oldLabel = Attach(pc, "Plain item");
        string Held(string label) => string.Join(";", Directory.EnumerateFiles(Path.Combine(pc.Root, "data", "backlog", label)).Order(StringComparer.Ordinal).Select(f => Path.GetFileName(f) + "=" + Convert.ToHexString(File.ReadAllBytes(f))));
        var before = Held(oldLabel);
        var file = await ExportOf(pc, "alpha");

        var result = await pc.Engine.ImportTeamAsync(file, "Alpha copy", Ct, asCopy: true);

        var copyLabel = Yawble.Core.Board.BoardStore.Label(pc.Scalar("SELECT id FROM backlog_items WHERE title = 'Plain item' AND team_id = $t;", ("$t", result.TeamId)));
        Assert.NotEqual(oldLabel, copyLabel);
        Assert.Equal(before, Held(copyLabel));
        Assert.Equal(before, Held(oldLabel));
        Assert.Equal(2, Directory.EnumerateDirectories(Path.Combine(pc.Root, "data", "backlog")).Count());
    }

    [Fact]
    public async Task AFolderThatAlreadyHoldsFiles_IsNeverWrittenInto_AndTheImportSaysSo()
    {
        var (home, _) = await ComputerWithAlpha();
        Attach(home, "Plain item");
        var file = await ExportOf(home, "alpha");
        var other = await ComputerWithItems("other");
        // The label the item will get is taken by a stray folder with a file of the person's own.
        var stray = Path.Combine(other.Root, "data", "backlog", Yawble.Core.Board.BoardStore.Label(other.Scalar("SELECT max(id) FROM backlog_items;") + 1));
        Directory.CreateDirectory(stray);
        File.WriteAllText(Path.Combine(stray, "mine.txt"), "keep me");

        var result = await other.Engine.ImportTeamAsync(file, null, Ct);

        Assert.Equal(["mine.txt"], Directory.EnumerateFiles(stray).Select(Path.GetFileName));
        Assert.Equal("keep me", File.ReadAllText(Path.Combine(stray, "mine.txt")));
        Assert.Contains(result.Needs, n => n.Contains("were not restored") && n.Contains(Path.GetFileName(stray)));
    }

    [Fact]
    public async Task AnImportThatFailsAfterSomeAttachmentsAreWritten_LeavesNoneOfThem()
    {
        var (home, _) = await ComputerWithAlpha();
        Attach(home, "Plain item");
        var file = await ExportOf(home, "alpha");
        var other = await ComputerWithItems("other");
        var backlog = Path.Combine(other.Root, "data", "backlog");
        using var cancel = new CancellationTokenSource();
        var ctx = new ImportContext
        {
            AppRoot = other.Root, DataDir = Path.Combine(other.Root, "data"), BranchPartRefusal = _ => null, KeyTaken = _ => false, FolderTaken = _ => false,
            Bundler = other.Git, ScriptFolderMaker = other.Scripts, Cancel = cancel.Token,
            // The first attachment written stops the import: the second is never written.
            Bytes = _ => { if (Directory.Exists(backlog) && Directory.EnumerateFiles(backlog, "*", SearchOption.AllDirectories).Any()) cancel.Cancel(); },
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.Run(() => TeamPackageImport.Apply(file, other.Db.ConnectionString, null, ctx), Ct));

        Assert.False(Directory.Exists(backlog));
        Assert.Equal(0, other.Scalar("SELECT count(*) FROM teams WHERE name = 'Alpha';"));
        Assert.Equal(5, other.Scalar("SELECT count(*) FROM backlog_items;"));
    }

    [Fact]
    public async Task AnAttachmentThatDoesNotMatchItsHash_RefusesTheFileBeforeAnythingIsWritten()
    {
        var (home, _) = await ComputerWithAlpha();
        var label = Attach(home, "Plain item");
        var file = await ExportOf(home, "alpha");
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Update))
        {
            zip.GetEntry($"backlog/{label}/notes.txt")!.Delete();
            using var w = new StreamWriter(zip.CreateEntry($"backlog/{label}/notes.txt").Open());
            w.Write("changed");
        }
        var other = await NewPc("other");

        var refusal = await Assert.ThrowsAsync<BusRefusal>(() => other.Engine.ImportTeamAsync(file, null, Ct));

        Assert.Equal("bad_file", refusal.Code);
        Assert.Contains($"backlog/{label}/notes.txt", refusal.Message);
        Assert.False(Directory.Exists(Path.Combine(other.Root, "data", "backlog")));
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

