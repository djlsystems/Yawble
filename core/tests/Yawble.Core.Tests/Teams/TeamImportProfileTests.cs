using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// Import of an essentials package: the members' clones are made again from the restored repositories at each member's
/// branch, homes start empty but for the listed home files, and the preview shows the profile and parts. A package from
/// before profiles imports as it always did. Fakes only: no git.
/// </summary>
public class TeamImportProfileTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-profile-").FullName;
    private readonly List<IDisposable> _owned = [];

    public void Dispose()
    {
        foreach (var d in _owned) d.Dispose();
        try { TestFiles.DeleteTree(_dir); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>A fake git: a restore makes the folder, a member clone writes the branch it is on.</summary>
    private sealed class FakeGit : ITeamRepoBundler, IMemberCloneMaker
    {
        public List<(string Dest, string? From, string? To)> Restored { get; } = [];
        public List<MemberClonePlan> Clones { get; } = [];

        public RepoBundleInfo Bundle(string repoPath, string bundleFile)
        {
            File.WriteAllText(bundleFile, "bundle of " + Path.GetFileName(repoPath));
            return new RepoBundleInfo(new Dictionary<string, string> { ["main"] = "abc123" }, null);
        }

        public void Restore(string bundleFile, string destPath, string? fromPart, string? toPart)
        {
            Directory.CreateDirectory(destPath);
            Restored.Add((destPath, fromPart, toPart));
        }

        public void CloneMember(MemberClonePlan plan, CancellationToken ct)
        {
            Assert.True(Directory.Exists(plan.SourcePath), "the clone's source is restored before the clone is made");
            Directory.CreateDirectory(plan.ClonePath);
            File.WriteAllText(Path.Combine(plan.ClonePath, "BRANCH"), plan.Branch);
            Clones.Add(plan);
        }
    }

    private sealed record Computer(string Root, TempDb Db, BusEngine Engine, FakeGit Git)
    {
        public long Scalar(string sql, params (string, object?)[] args)
        {
            using var c = Yawble.Core.Storage.Db.Open(Db.ConnectionString);
            return c.ScalarLong(sql, args);
        }

        public string? Text(string sql, params (string, object?)[] args)
        {
            using var c = Yawble.Core.Storage.Db.Open(Db.ConnectionString);
            return c.ScalarString(sql, args);
        }

        public void Exec(string sql, params (string, object?)[] args)
        {
            using var c = Yawble.Core.Storage.Db.Open(Db.ConnectionString);
            c.Exec(sql, args);
        }
    }

    private sealed class Disposer(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    private async Task<Computer> NewComputer(string name)
    {
        var root = Path.Combine(_dir, name);
        Directory.CreateDirectory(root);
        var db = new TempDb();
        var git = new FakeGit();
        var engine = new BusEngine(new BusStore(db.ConnectionString) { AppDataRoot = root }, new ScriptedRunner(),
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false })
        { DrainPoll = TimeSpan.FromMilliseconds(10), TeamBundler = git };
        await engine.StartAsync(Ct);
        _owned.Add(db);
        _owned.Add(new Disposer(() => engine.DisposeAsync().AsTask().GetAwaiter().GetResult()));
        return new Computer(root, db, engine, git);
    }

    /// <summary>
    /// Alpha with a Manager and Ada, the team's repository (base main), a writable extra "tools" (base develop) and a
    /// read-only one, Ada's clone row on her branch, and in Ada's home a small file and a clone with a stray file.
    /// </summary>
    private async Task<string> ExportAlpha()
    {
        var pc = await NewComputer("source");
        var id = await pc.Engine.CreateTeamAsync("Alpha", ct: Ct);
        await pc.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        var teamRoot = Path.Combine(pc.Root, "teams", pc.Text("SELECT folder FROM teams WHERE id = $id;", ("$id", id))!);
        Directory.CreateDirectory(Path.Combine(teamRoot, "documents"));
        File.WriteAllText(Path.Combine(teamRoot, "documents", "notes.md"), "# notes");
        Directory.CreateDirectory(Path.Combine(teamRoot, "members", "Ada", "home"));
        File.WriteAllText(Path.Combine(teamRoot, "members", "Ada", "home", "todo.txt"), "todo");
        Directory.CreateDirectory(Path.Combine(teamRoot, "repo"));
        Directory.CreateDirectory(Path.Combine(teamRoot, "repos", "tools"));
        Directory.CreateDirectory(Path.Combine(teamRoot, "reference", "docs"));
        pc.Exec("INSERT INTO team_repos (team_id, path, managed, base_branch, created_at) VALUES ($id, 'repo', 1, 'main', 't');", ("$id", id));
        pc.Exec("INSERT INTO team_extra_repos (team_id, name, path, writable, base_branch, created_at) VALUES ($id, 'tools', 'repos/tools', 1, 'develop', 't');", ("$id", id));
        pc.Exec("INSERT INTO team_extra_repos (team_id, name, path, writable, base_branch, created_at) VALUES ($id, 'docs', 'reference/docs', 0, 'main', 't');", ("$id", id));
        var ada = pc.Scalar("SELECT id FROM members WHERE team_id = $id AND name = 'Ada';", ("$id", id));
        pc.Exec("INSERT INTO member_clones (member_id, path, branch, created_at) VALUES ($m, 'members/Ada/repo', 'members/alpha/ada', 't');", ("$m", ada));
        pc.Exec("INSERT INTO member_extra_clones (member_id, repo_name, path, branch, created_at) VALUES ($m, 'tools', 'members/Ada/repos/tools', 'members/alpha/ada', 't');", ("$m", ada));
        var file = Path.Combine(_dir, "alpha.yawble-team");
        await pc.Engine.ExportTeamAsync(id, file, Ct);
        return file;
    }

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    /// <summary>
    /// The export card's essentials manifest, written here until that card lands: profile, parts with the listed home
    /// files, those files in the package, and (as a guard) a home file and a clone file the list does not name.
    /// </summary>
    private string MakeEssentials(string legacy, IReadOnlyList<string> homeFiles, string? listedButAbsent = null, string name = "alpha-essentials.yawble-team")
    {
        var file = Path.Combine(_dir, name);
        File.Copy(legacy, file, overwrite: true);
        using var zip = ZipFile.Open(file, ZipArchiveMode.Update);
        var entry = zip.GetEntry("manifest.json")!;
        JsonObject manifest;
        using (var s = entry.Open()) manifest = (JsonObject)JsonNode.Parse(s)!;
        entry.Delete();
        var files = (JsonArray)manifest["files"]!;
        void Add(string path, string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            if (zip.GetEntry("files/" + path) is { } old) old.Delete();
            using (var w = zip.CreateEntry("files/" + path).Open()) w.Write(bytes);
            foreach (var f in files.Where(f => f?["path"]?.GetValue<string>() == path).ToList()) files.Remove(f);
            files.Add(new JsonObject { ["path"] = path, ["sha256"] = Sha(bytes) });
        }
        foreach (var h in homeFiles) Add("team/" + h, "large " + h);
        Add("team/members/Ada/home/todo.txt", "todo");
        Add("team/members/Ada/repo/stray.txt", "a clone file");
        manifest["profile"] = "essentials";
        var listed = new JsonArray([.. homeFiles.Select(h => (JsonNode?)h)]);
        if (listedButAbsent is not null) listed.Add(listedButAbsent);
        manifest["parts"] = new JsonArray(
            new JsonObject { ["key"] = "transcripts", ["days"] = 30, ["files"] = new JsonArray() },
            new JsonObject { ["key"] = "closedDeliverables", ["days"] = null, ["files"] = new JsonArray() },
            new JsonObject { ["key"] = "homeFiles", ["days"] = null, ["files"] = listed });
        using (var w = new StreamWriter(zip.CreateEntry("manifest.json").Open())) w.Write(manifest.ToJsonString());
        return file;
    }

    private static string ManagerOf(Computer c, long teamId) => c.Text("SELECT name FROM members WHERE team_id = $t AND role = 'manager';", ("$t", teamId))!;

    [Fact]
    public async Task Essentials_RebuildsEachMembersClones_AtTheirBranch_FromTheRestoredRepositories()
    {
        var file = MakeEssentials(await ExportAlpha(), ["members/Ada/home/big.bin"]);
        var target = await NewComputer("target");

        var result = await target.Engine.ImportTeamAsync(file, null, Ct);

        var manager = ManagerOf(target, result.TeamId);
        var root = result.TeamRoot;
        var clones = target.Git.Clones;
        // The team's repository and the writable extra, for each of the two members; never the read-only one.
        Assert.Equal(4, clones.Count);
        Assert.DoesNotContain(clones, p => p.Repo == "docs");
        var adaMain = clones.Single(p => p.Member == "Ada" && p.Repo == "repo");
        Assert.Equal(Path.Combine(root, "members", "Ada", "repo"), adaMain.ClonePath);
        Assert.Equal(Path.Combine(root, "repo"), adaMain.SourcePath);
        Assert.Equal("members/alpha/ada", adaMain.Branch);
        Assert.Equal("main", adaMain.BaseBranch);
        Assert.Equal("Alpha", adaMain.Team);
        var adaTools = clones.Single(p => p.Member == "Ada" && p.Repo == "tools");
        Assert.Equal(Path.Combine(root, "members", "Ada", "repos", "tools"), adaTools.ClonePath);
        Assert.Equal(Path.Combine(root, "repos", "tools"), adaTools.SourcePath);
        Assert.Equal("develop", adaTools.BaseBranch);
        Assert.Equal("members/alpha/ada", adaTools.Branch);
        // The Manager's clone is on the team branch.
        var mgr = clones.Single(p => p.Member == manager && p.Repo == "repo");
        Assert.Equal("team/alpha", mgr.Branch);
        Assert.Equal(Path.Combine(root, "members", manager, "repo"), mgr.ClonePath);
        Assert.Equal("members/alpha/ada", File.ReadAllText(Path.Combine(root, "members", "Ada", "repo", "BRANCH")));
        // The rows name the clones where they are now; nothing of the package's clone was written.
        var adaId = target.Scalar("SELECT id FROM members WHERE team_id = $t AND name = 'Ada';", ("$t", result.TeamId));
        Assert.Equal("members/Ada/repo", target.Text("SELECT path FROM member_clones WHERE member_id = $m;", ("$m", adaId)));
        Assert.Equal("members/Ada/repos/tools", target.Text("SELECT path FROM member_extra_clones WHERE member_id = $m AND repo_name = 'tools';", ("$m", adaId)));
        Assert.False(File.Exists(Path.Combine(root, "members", "Ada", "repo", "stray.txt")));
    }

    [Fact]
    public async Task Essentials_UnderANewName_ClonesTakeTheNewBranchPart()
    {
        var file = MakeEssentials(await ExportAlpha(), []);
        var target = await NewComputer("target");

        var result = await target.Engine.ImportTeamAsync(file, "Beta Team", Ct);

        Assert.Equal("beta-team", result.BranchPart);
        Assert.All(target.Git.Restored, r => Assert.Equal(("alpha", "beta-team"), (r.From, r.To)));
        var manager = ManagerOf(target, result.TeamId);
        Assert.Equal("members/beta-team/ada", target.Git.Clones.Single(p => p.Member == "Ada" && p.Repo == "repo").Branch);
        Assert.Equal("members/beta-team/ada", target.Git.Clones.Single(p => p.Member == "Ada" && p.Repo == "tools").Branch);
        Assert.Equal("team/beta-team", target.Git.Clones.Single(p => p.Member == manager && p.Repo == "repo").Branch);
        Assert.All(target.Git.Clones, p => Assert.Equal("Beta Team", p.Team));
        var adaId = target.Scalar("SELECT id FROM members WHERE team_id = $t AND name = 'Ada';", ("$t", result.TeamId));
        Assert.Equal("members/beta-team/ada", target.Text("SELECT branch FROM member_clones WHERE member_id = $m;", ("$m", adaId)));
    }

    [Fact]
    public async Task Essentials_HomesAreFresh_ButForTheListedHomeFiles()
    {
        var file = MakeEssentials(await ExportAlpha(), ["members/Ada/home/big.bin", "members/Ada/home/data/set.csv"]);
        var target = await NewComputer("target");

        var result = await target.Engine.ImportTeamAsync(file, null, Ct);

        var home = Path.Combine(result.TeamRoot, "members", "Ada", "home");
        Assert.Equal("large members/Ada/home/big.bin", File.ReadAllText(Path.Combine(home, "big.bin")));
        Assert.True(File.Exists(Path.Combine(home, "data", "set.csv")));
        Assert.False(File.Exists(Path.Combine(home, "todo.txt")), "a home file the list does not name stays behind");
        Assert.Equal(2, Directory.EnumerateFiles(home, "*", SearchOption.AllDirectories).Count());
        var managerHome = Path.Combine(result.TeamRoot, "members", ManagerOf(target, result.TeamId), "home");
        Assert.True(Directory.Exists(managerHome));
        Assert.Empty(Directory.EnumerateFileSystemEntries(managerHome));
        Assert.True(File.Exists(Path.Combine(result.TeamRoot, "documents", "notes.md")));
    }

    [Fact]
    public async Task Preview_ShowsTheProfileAndParts_AsTheManifestHasThem()
    {
        var file = MakeEssentials(await ExportAlpha(), ["members/Ada/home/big.bin"]);
        var target = await NewComputer("target");

        var preview = await target.Engine.ImportPreviewAsync(file, null, Ct);

        Assert.True(preview.CanImport);
        Assert.Equal("essentials", preview.Profile);
        Assert.Equal(["transcripts", "closedDeliverables", "homeFiles"], preview.Parts.Select(p => p.Key));
        Assert.Equal(30, preview.Parts[0].Days);
        Assert.Null(preview.Parts[1].Days);
        Assert.Empty(preview.Parts[0].Files);
        Assert.Equal(["members/Ada/home/big.bin"], preview.Parts[2].Files);
        Assert.False(Directory.Exists(Path.Combine(target.Root, "teams")));
    }

    [Fact]
    public async Task ALegacyPackage_PreviewsAsEverything_AndImportsAsBefore()
    {
        var file = await ExportAlpha();
        var target = await NewComputer("target");

        var preview = await target.Engine.ImportPreviewAsync(file, null, Ct);
        Assert.Equal("everything", preview.Profile);
        Assert.Empty(preview.Parts);

        var result = await target.Engine.ImportTeamAsync(file, null, Ct);
        // Homes come whole and no clone is made: the package's own files are what the team gets.
        Assert.True(File.Exists(Path.Combine(result.TeamRoot, "members", "Ada", "home", "todo.txt")));
        Assert.Empty(target.Git.Clones);
        Assert.Equal(2, target.Git.Restored.Count);
        var adaId = target.Scalar("SELECT id FROM members WHERE team_id = $t AND name = 'Ada';", ("$t", result.TeamId));
        Assert.Equal("members/alpha/ada", target.Text("SELECT branch FROM member_clones WHERE member_id = $m;", ("$m", adaId)));
    }

    [Theory]
    [InlineData("members/Ada/notes.txt")]
    [InlineData("documents/x.md")]
    [InlineData("members/Ada/home/../../../escape.txt")]
    public async Task AHomeFileOutsideAMembersHome_IsRefused_AndNothingIsLeft(string listed)
    {
        var file = MakeEssentials(await ExportAlpha(), [], listedButAbsent: listed);
        var target = await NewComputer("target");

        var refused = await Assert.ThrowsAsync<BusRefusal>(() => target.Engine.ImportTeamAsync(file, null, Ct));

        Assert.Contains("outside a member's home", refused.Message);
        Assert.Equal(0, target.Scalar("SELECT count(*) FROM teams;"));
        Assert.Empty(target.Git.Clones);
    }

    [Fact]
    public async Task AListedHomeFileThePackageDoesNotHold_IsRefused()
    {
        var file = MakeEssentials(await ExportAlpha(), [], listedButAbsent: "members/Ada/home/gone.bin");
        var target = await NewComputer("target");

        var refused = await Assert.ThrowsAsync<BusRefusal>(() => target.Engine.ImportTeamAsync(file, null, Ct));

        Assert.Contains("does not hold", refused.Message);
        Assert.Equal(0, target.Scalar("SELECT count(*) FROM teams;"));
    }

    [Fact]
    public async Task AFailedClone_LeavesNoTeamRowNorFolder()
    {
        var file = MakeEssentials(await ExportAlpha(), ["members/Ada/home/big.bin"]);
        var target = await NewComputer("target");
        target.Engine.TeamBundler = new FailingCloneGit();

        await Assert.ThrowsAnyAsync<Exception>(() => target.Engine.ImportTeamAsync(file, null, Ct));

        Assert.Equal(0, target.Scalar("SELECT count(*) FROM teams;"));
        var teams = Path.Combine(target.Root, "teams");
        Assert.True(!Directory.Exists(teams) || !Directory.EnumerateFileSystemEntries(teams).Any());
    }

    private sealed class FailingCloneGit : ITeamRepoBundler, IMemberCloneMaker
    {
        public RepoBundleInfo Bundle(string repoPath, string bundleFile) => throw new InvalidOperationException();
        public void Restore(string bundleFile, string destPath, string? fromPart, string? toPart) => Directory.CreateDirectory(destPath);
        public void CloneMember(MemberClonePlan plan, CancellationToken ct) => throw new IOException("the clone could not be made");
    }
}
