using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Bus;
using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Policy;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>Export team and Import team: the package, the preview's blocking issues, the name-clash step and the staging merge. Fakes only: no git, no program.</summary>
public class TeamPackageTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-package-").FullName;
    private readonly List<IDisposable> _dbs = [];

    public void Dispose()
    {
        foreach (var d in _dbs) d.Dispose();
        try { TestFiles.DeleteTree(_dir); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class FakeBundler : ITeamRepoBundler
    {
        public List<string> Bundled { get; } = [];
        public List<string> Restored { get; } = [];
        public List<(string? From, string? To)> Renames { get; } = [];
        public bool FailRestore { get; set; }

        public RepoBundleInfo Bundle(string repoPath, string bundleFile)
        {
            File.WriteAllText(bundleFile, "bundle of " + repoPath);
            Bundled.Add(repoPath);
            return new RepoBundleInfo(new Dictionary<string, string> { ["main"] = "abc123" }, "https://example.test/alpha.git");
        }

        public void Restore(string bundleFile, string destPath, string? fromPart, string? toPart)
        {
            if (FailRestore) throw new InvalidOperationException("the bundle could not be restored");
            Directory.CreateDirectory(destPath);
            File.WriteAllText(Path.Combine(destPath, "restored.txt"), File.ReadAllText(bundleFile));
            Restored.Add(destPath);
            Renames.Add((fromPart, toPart));
        }
    }

    /// <summary>A computer: its own app root and database, an engine over them and a fake git.</summary>
    private sealed class Computer(string root, TempDb db, BusEngine engine, FakeBundler git)
    {
        public string Root => root;
        public TempDb Db => db;
        public BusEngine Engine => engine;
        public FakeBundler Git => git;
        public string Teams => Path.Combine(root, "teams");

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
    }

    private async Task<Computer> NewComputer(string name)
    {
        var root = Path.Combine(_dir, name);
        Directory.CreateDirectory(root);
        var db = new TempDb();
        var git = new FakeBundler();
        var engine = new BusEngine(new BusStore(db.ConnectionString) { AppDataRoot = root }, new ScriptedRunner(),
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false })
        { DrainPoll = TimeSpan.FromMilliseconds(10), TeamBundler = git };
        await engine.StartAsync(Ct);
        _dbs.Add(db);
        _dbs.Add(new Disposer(() => engine.DisposeAsync().AsTask().GetAwaiter().GetResult()));
        return new Computer(root, db, engine, git);
    }

    private sealed class Disposer(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    /// <summary>Alpha with a member, a message, a deliverable, a card, a document, a sign-in file and a repository.</summary>
    private async Task<(Computer Source, long TeamId)> SourceWithAlpha()
    {
        var pc = await NewComputer("source");
        var id = await pc.Engine.CreateTeamAsync("Alpha", ct: Ct);
        await pc.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        await pc.Engine.PersonTellAsync("Alpha", "Ada", "please start", ct: Ct);
        pc.Exec("INSERT INTO board_cards (team, title, created_at, updated_at) VALUES ('Alpha', 'A card', 't', 't');");
        pc.Exec("UPDATE teams SET env = $e WHERE id = $id;", ("$e", "{\"API_TOKEN\":\"enc:v1:SECRETVALUE\"}"), ("$id", id));
        var folder = pc.Text("SELECT folder FROM teams WHERE id = $id;", ("$id", id))!;
        var teamRoot = Path.Combine(pc.Teams, folder);
        Directory.CreateDirectory(Path.Combine(teamRoot, "documents"));
        File.WriteAllText(Path.Combine(teamRoot, "documents", "notes.md"), "# notes");
        Directory.CreateDirectory(Path.Combine(teamRoot, "members", "Ada", "home", ".claude"));
        File.WriteAllText(Path.Combine(teamRoot, "members", "Ada", "home", ".claude", ".credentials.json"), "{\"token\":\"SIGNIN\"}");
        File.WriteAllText(Path.Combine(teamRoot, "members", "Ada", "home", "todo.txt"), "todo");
        Directory.CreateDirectory(Path.Combine(teamRoot, "repo"));
        pc.Exec("INSERT INTO team_repos (team_id, path, managed, base_branch, created_at) VALUES ($id, 'repo', 1, 'main', 't');", ("$id", id));
        return (pc, id);
    }

    private string Export(Computer source, long teamId, string name = "alpha.yawble-team")
    {
        var file = Path.Combine(_dir, name);
        source.Engine.ExportTeamAsync(teamId, file, Ct).GetAwaiter().GetResult();
        return file;
    }

    private static string AllText(string file)
    {
        using var zip = ZipFile.OpenRead(file);
        var sb = new StringBuilder();
        foreach (var e in zip.Entries)
        {
            using var r = new StreamReader(e.Open());
            sb.AppendLine(e.FullName).AppendLine(r.ReadToEnd());
        }
        return sb.ToString();
    }

    [Fact]
    public async Task Export_WritesOneFile_NamedByTheUid_PausesTheTeam_AndCarriesNoSecretNorSignIn()
    {
        var (source, id) = await SourceWithAlpha();
        var file = Export(source, id);

        Assert.True(File.Exists(file));
        Assert.False(File.Exists(file + ".partial"));
        using var zip = ZipFile.OpenRead(file);
        var manifest = JsonNode.Parse(new StreamReader(zip.GetEntry("manifest.json")!.Open()).ReadToEnd())!;
        Assert.Equal("yawble-team-export", manifest["format"]!.GetValue<string>());
        Assert.Equal("Alpha", manifest["team"]!["name"]!.GetValue<string>());
        var uid = TeamKeys.UidOf((byte[])GetBlob(source, id));
        Assert.Equal(uid.ToString("D"), manifest["team"]!["uid"]!.GetValue<string>());
        Assert.NotNull(zip.GetEntry("db/members.jsonl"));
        Assert.NotNull(zip.GetEntry("db/messages.jsonl"));
        Assert.NotNull(zip.GetEntry("files/team/documents/notes.md"));
        Assert.NotNull(zip.GetEntry("files/team/members/Ada/home/todo.txt"));
        Assert.NotNull(zip.GetEntry("git/repo.bundle"));
        Assert.Equal("API_TOKEN", manifest["secrets"]![0]!["name"]!.GetValue<string>());

        var all = AllText(file);
        Assert.DoesNotContain("SECRETVALUE", all);
        Assert.DoesNotContain("SIGNIN", all);
        Assert.Null(zip.GetEntry("files/team/members/Ada/home/.claude/.credentials.json"));
        Assert.Contains(".credentials.json", manifest["excluded"]!.ToJsonString());
        Assert.Single(source.Git.Bundled);
        Assert.True((await source.Engine.TeamsAsync(Ct)).Single().Paused);
    }

    private static object GetBlob(Computer c, long id)
    {
        using var db = Yawble.Core.Storage.Db.Open(c.Db.ConnectionString);
        return db.Scalar("SELECT uid FROM teams WHERE id = $id;", ("$id", id))!;
    }

    [Fact]
    public async Task Export_OfAnArchivedOrBadFolder_LeavesNothingHalfWritten()
    {
        var (source, id) = await SourceWithAlpha();
        var file = Path.Combine(_dir, "x", "out.yawble-team");
        source.Engine.TeamBundler = new ThrowingBundler();
        await Assert.ThrowsAsync<BusRefusal>(() => source.Engine.ExportTeamAsync(id, file, Ct));
        Assert.False(File.Exists(file));
        Assert.False(File.Exists(file + ".partial"));
    }

    private sealed class ThrowingBundler : ITeamRepoBundler
    {
        public RepoBundleInfo Bundle(string repoPath, string bundleFile) => throw new InvalidOperationException("disk full");
        public void Restore(string bundleFile, string destPath, string? fromPart, string? toPart) => throw new InvalidOperationException();
    }

    [Fact]
    public async Task Preview_OfANewTeam_ChangesNothing_AndListsWhatIsInside()
    {
        var (source, id) = await SourceWithAlpha();
        var file = Export(source, id);
        var target = await NewComputer("target");
        var teamsBefore = target.Scalar("SELECT count(*) FROM teams;");

        var preview = await target.Engine.ImportPreviewAsync(file, null, Ct);

        Assert.True(preview.CanImport);
        Assert.Equal("Alpha", preview.Team!.Name);
        Assert.Equal(1, preview.Counts["cards"]);
        Assert.Equal(2, preview.Counts["members"]);
        Assert.Contains(preview.Issues, i => i.Code == "secrets" && !i.Blocking);
        Assert.Contains(preview.Repos, r => r.Role == "team" && r.RemoteUrl == "https://example.test/alpha.git");
        Assert.Equal(teamsBefore, target.Scalar("SELECT count(*) FROM teams;"));
        Assert.False(Directory.Exists(target.Teams));
    }

    [Theory]
    [InlineData("Alpha")]
    [InlineData("ALPHA")]
    public async Task ASameNameTeam_BlocksTheImport_SuggestsANewName_AndNeverMerges(string existing)
    {
        var (source, id) = await SourceWithAlpha();
        var file = Export(source, id);
        var target = await NewComputer("target");
        await target.Engine.CreateTeamAsync(existing, ct: Ct);
        await target.Engine.AddMemberAsync(existing, "Bob", ct: Ct);
        var membersBefore = target.Scalar("SELECT count(*) FROM members;");

        var preview = await target.Engine.ImportPreviewAsync(file, null, Ct);

        Assert.False(preview.CanImport);
        Assert.Contains(preview.Issues, i => i.Code == "name_taken" && i.Blocking);
        Assert.Equal("Alpha (2)", preview.SuggestedName);
        var refused = await Assert.ThrowsAsync<BusRefusal>(() => target.Engine.ImportTeamAsync(file, null, Ct));
        Assert.Equal("name_taken", refused.Code);
        Assert.Equal(membersBefore, target.Scalar("SELECT count(*) FROM members;"));
        Assert.Equal(1, target.Scalar("SELECT count(*) FROM teams;"));
        // Typing the same name again is still blocked; the chosen one is checked live.
        Assert.False((await target.Engine.ImportPreviewAsync(file, existing.ToLowerInvariant(), Ct)).CanImport);
        Assert.True((await target.Engine.ImportPreviewAsync(file, "Alpha (2)", Ct)).CanImport);
    }

    [Fact]
    public async Task ImportUnderANewName_FollowsTheNameEverywhere_AndLandsPaused()
    {
        var (source, id) = await SourceWithAlpha();
        var file = Export(source, id);
        var target = await NewComputer("target");
        var other = await target.Engine.CreateTeamAsync("alpha", ct: Ct);
        await target.Engine.AddMemberAsync("alpha", "Bob", ct: Ct);
        await target.Engine.PersonTellAsync("alpha", "Bob", "target work", ct: Ct);
        var targetMessages = target.Scalar("SELECT count(*) FROM messages WHERE team_id = $t;", ("$t", other));
        var sourceMessages = source.Scalar("SELECT count(*) FROM messages WHERE team_id = $t;", ("$t", id));

        target.Exec("INSERT OR REPLACE INTO board_cursor (id, seq) VALUES (1, (SELECT max(seq) FROM messages));");
        var result = await target.Engine.ImportTeamAsync(file, "Alpha (2)", Ct);

        Assert.Equal("Alpha (2)", result.Name);
        Assert.Equal(2, target.Scalar("SELECT count(*) FROM teams;"));
        Assert.Equal("Alpha (2)", target.Text("SELECT name FROM teams WHERE id = $id;", ("$id", result.TeamId)));
        Assert.Equal("alpha", target.Text("SELECT name FROM teams WHERE id = $id;", ("$id", other)));
        Assert.NotNull(target.Text("SELECT paused_at FROM teams WHERE id = $id;", ("$id", result.TeamId)));
        Assert.Equal(source.Text("SELECT hex(uid) FROM teams WHERE id = $id;", ("$id", id)), target.Text("SELECT hex(uid) FROM teams WHERE id = $id;", ("$id", result.TeamId)));
        // The old team's rows are untouched; the imported ones are the team's own.
        Assert.True(target.Scalar("SELECT count(*) FROM messages WHERE team_id = $t;", ("$t", other)) >= targetMessages);
        Assert.Equal(0, target.Scalar("SELECT count(*) FROM messages WHERE team_id = $t AND source LIKE '%/Ada';", ("$t", other)));
        Assert.True(sourceMessages >= 1 && target.Scalar("SELECT count(*) FROM messages WHERE team_id = $t;", ("$t", result.TeamId)) >= sourceMessages);
        Assert.Equal(1, target.Scalar("SELECT count(*) FROM members WHERE team_id = $t AND name = 'Ada';", ("$t", result.TeamId)));
        Assert.Equal(0, target.Scalar("SELECT count(*) FROM members WHERE team_id = $t AND name = 'Ada';", ("$t", other)));
        // Work from before the import shows on the renamed team: messages' addresses, the card, the deliverable's team link.
        Assert.Equal(0, target.Scalar("SELECT count(*) FROM messages WHERE team_id = $t AND (source LIKE 'Alpha/%' OR type LIKE '%Alpha/Ada');", ("$t", result.TeamId)));
        Assert.True(target.Scalar("SELECT count(*) FROM messages WHERE team_id = $t AND type = 'agent.instruction.Alpha (2)/Ada';", ("$t", result.TeamId)) >= 1);
        Assert.Equal(1, target.Scalar("SELECT count(*) FROM board_cards WHERE team_id = $t AND team = 'Alpha (2)';", ("$t", result.TeamId)));
        Assert.Equal(0, target.Scalar("SELECT count(*) FROM board_cards WHERE team = 'Alpha';"));
        Assert.True(target.Scalar("SELECT count(*) FROM deliverable_teams WHERE team_id = $t;", ("$t", result.TeamId)) >= 1);
        Assert.Equal(0, target.Scalar("SELECT count(*) FROM deliverable_teams WHERE team_id = $t AND team = 'alpha';", ("$t", result.TeamId)));
        // The card keeps the number the source showed; no id collides with the target team's rows.
        Assert.Equal(source.Scalar("SELECT number FROM board_cards;"), target.Scalar("SELECT number FROM board_cards WHERE team_id = $t;", ("$t", result.TeamId)));
        Assert.Equal(0, target.Scalar("SELECT count(*) FROM pragma_foreign_key_check;"));
        // The renamed team has its own branch part, and its repository is restored into its own folder.
        Assert.Equal("alpha-2", result.BranchPart);
        Assert.Equal(("alpha", "alpha-2"), target.Git.Renames.Single());
        Assert.True(File.Exists(Path.Combine(result.TeamRoot, "repo", "restored.txt")));
        Assert.True(File.Exists(Path.Combine(result.TeamRoot, "documents", "notes.md")));
        Assert.True(File.Exists(Path.Combine(result.TeamRoot, "members", "Ada", "home", "todo.txt")));
        Assert.Equal(TeamFolderNames.ReadMarker(result.TeamRoot), TeamKeys.UidOf((byte[])GetBlob(target, result.TeamId)));
        // No variable value came with it.
        Assert.Equal("{}", target.Text("SELECT env FROM teams WHERE id = $id;", ("$id", result.TeamId)));
        // The board does not replay the imported messages.
        Assert.True(target.Scalar("SELECT seq FROM board_cursor;") >= target.Scalar("SELECT max(seq) FROM messages WHERE team_id = $t;", ("$t", result.TeamId)));
    }

    [Fact]
    public async Task TheSameTeamTwice_IsBlocked_WithoutADuplicate()
    {
        var (source, id) = await SourceWithAlpha();
        var file = Export(source, id);
        var target = await NewComputer("target");
        await target.Engine.ImportTeamAsync(file, null, Ct);

        var preview = await target.Engine.ImportPreviewAsync(file, "Alpha (2)", Ct);

        Assert.False(preview.CanImport);
        Assert.Contains(preview.Issues, i => i.Code == "already_here" && i.Message == "This team is already on this computer.");
        await Assert.ThrowsAsync<BusRefusal>(() => target.Engine.ImportTeamAsync(file, "Alpha (2)", Ct));
        Assert.Equal(1, target.Scalar("SELECT count(*) FROM teams;"));
        // The team the file came from is on its own computer too.
        Assert.Contains((await source.Engine.ImportPreviewAsync(file, "Elsewhere", Ct)).Issues, i => i.Code == "already_here");
    }

    [Fact]
    public async Task NamesThatDiffer_ButShareABranchPart_AreBlocked_AndTheSuggestionHasItsOwn()
    {
        var (source, id) = await SourceWithAlpha();
        var file = Export(source, id);
        var target = await NewComputer("target");
        await target.Engine.CreateTeamAsync("Alpha-", ct: Ct);

        var preview = await target.Engine.ImportPreviewAsync(file, null, Ct);

        Assert.False(preview.CanImport);
        Assert.Contains(preview.Issues, i => i.Code == "branch_part_taken" && i.Blocking);
        Assert.Equal("Alpha (2)", preview.SuggestedName);
        var result = await target.Engine.ImportTeamAsync(file, preview.SuggestedName, Ct);
        Assert.Equal("alpha-2", result.BranchPart);
    }

    [Fact]
    public async Task ACancelAtTheNameStep_LeavesNothing_AndAFailedImportLeavesNoTeamRowOrFolder()
    {
        var (source, id) = await SourceWithAlpha();
        var file = Export(source, id);
        var target = await NewComputer("target");
        await target.Engine.CreateTeamAsync("Alpha", ct: Ct);
        var dbBefore = target.Scalar("SELECT (SELECT count(*) FROM teams) + (SELECT count(*) FROM members) + (SELECT count(*) FROM messages);");
        var foldersBefore = Directory.Exists(target.Teams) ? Directory.GetDirectories(target.Teams).Length : 0;

        // The person previews, sees the clash and cancels: only the preview ran.
        await target.Engine.ImportPreviewAsync(file, null, Ct);
        Assert.Equal(dbBefore, target.Scalar("SELECT (SELECT count(*) FROM teams) + (SELECT count(*) FROM members) + (SELECT count(*) FROM messages);"));

        // An import that fails half way (the repository cannot be restored) leaves no row and no folder.
        target.Git.FailRestore = true;
        await Assert.ThrowsAnyAsync<Exception>(() => target.Engine.ImportTeamAsync(file, "Alpha (2)", Ct));
        Assert.Equal(dbBefore, target.Scalar("SELECT (SELECT count(*) FROM teams) + (SELECT count(*) FROM members) + (SELECT count(*) FROM messages);"));
        Assert.Equal(foldersBefore, Directory.Exists(target.Teams) ? Directory.GetDirectories(target.Teams).Length : 0);
    }

    [Fact]
    public async Task ADamagedOrForeignFile_IsBlocked_WithAClearIssue()
    {
        var (source, id) = await SourceWithAlpha();
        var file = Export(source, id);
        var target = await NewComputer("target");

        var notZip = Path.Combine(_dir, "not.yawble-team");
        File.WriteAllText(notZip, "hello");
        Assert.Contains((await target.Engine.ImportPreviewAsync(notZip, null, Ct)).Issues, i => i.Code == "bad_file" && i.Blocking);
        Assert.Contains((await target.Engine.ImportPreviewAsync(Path.Combine(_dir, "missing.yawble-team"), null, Ct)).Issues, i => i.Code == "bad_file");

        var tampered = Path.Combine(_dir, "tampered.yawble-team");
        File.Copy(file, tampered);
        using (var zip = ZipFile.Open(tampered, ZipArchiveMode.Update))
        {
            zip.GetEntry("files/team/documents/notes.md")!.Delete();
            using var w = new StreamWriter(zip.CreateEntry("files/team/documents/notes.md").Open());
            w.Write("changed");
        }
        Assert.Contains((await target.Engine.ImportPreviewAsync(tampered, null, Ct)).Issues, i => i.Code == "bad_file");

        var newer = Path.Combine(_dir, "newer.yawble-team");
        File.Copy(file, newer);
        using (var zip = ZipFile.Open(newer, ZipArchiveMode.Update))
        {
            JsonNode manifest;
            using (var reader = new StreamReader(zip.GetEntry("manifest.json")!.Open())) manifest = JsonNode.Parse(reader.ReadToEnd())!;
            ((JsonArray)manifest["schema"]!["migrations"]!).Add("9999_from_the_future");
            zip.GetEntry("manifest.json")!.Delete();
            using var w = new StreamWriter(zip.CreateEntry("manifest.json").Open());
            w.Write(manifest.ToJsonString());
        }
        var preview = await target.Engine.ImportPreviewAsync(newer, null, Ct);
        Assert.Contains(preview.Issues, i => i.Code == "newer_schema" && i.Message.Contains("Update Yawble"));
        Assert.False(preview.CanImport);
    }

    [Fact]
    public void AnEntryThatClimbsOutOfTheFolder_IsRefused()
    {
        Assert.Throws<PackageRefusal>(() => TeamPackageImport.SafeJoin(_dir, "../outside.txt"));
        Assert.Throws<PackageRefusal>(() => TeamPackageImport.SafeJoin(_dir, "a/../../outside.txt"));
        Assert.StartsWith(_dir, TeamPackageImport.SafeJoin(_dir, "a/b.txt"));
    }

    [Fact]
    public void TheSuggestedFileName_IsKeyNameDate()
    {
        Assert.Equal("ENG-Yawble-Team-2026-12-17.yawble-team",
            TeamPackage.SuggestedFileName("ENG", "Yawble/Team", new DateTimeOffset(2026, 12, 17, 1, 0, 0, TimeSpan.Zero)));
    }

    [Fact]
    public void TheBranchesOfARenamedTeam_TakeTheNewPart()
    {
        Assert.Equal("team/beta", GitRepoBundler.Renamed("team/alpha", "alpha", "beta"));
        Assert.Equal("members/beta/Ada", GitRepoBundler.Renamed("members/alpha/Ada", "alpha", "beta"));
        Assert.Equal("main", GitRepoBundler.Renamed("main", "alpha", "beta"));
        Assert.Equal("team/alpha", GitRepoBundler.Renamed("team/alpha", null, null));
    }

    [Fact]
    public void EveryTableTheRegistryCarries_ComesWithItsRowsAndLeavesSharedOnesOut()
    {
        using var db = new TempDb();
        using var c = Yawble.Core.Storage.Db.Open(db.ConnectionString);
        var (carried, skipped) = TeamPackageSchema.Plan(c);
        var names = carried.Select(t => t.Name).ToHashSet();
        Assert.Contains("members", names);
        Assert.Contains("messages", names);
        Assert.Contains("board_cards", names);
        Assert.DoesNotContain("connections", names);
        Assert.DoesNotContain("audit_log", names);
        Assert.Contains(skipped, s => s.Table == "connections");
        Assert.Contains(skipped, s => s.Table == "backlog_items");
        // Every id column of a carried table is in a space the owner of which is carried, or has no space.
        foreach (var t in carried) foreach (var space in t.Spaces.Values) Assert.Contains(carried, x => x.Name == TeamPackageSchema.Owner(space).Table);
    }

    [Fact]
    public async Task TheCloudIsNotNeeded_ExportAndImportRunWithNoLinkAndNoAccount()
    {
        var (source, id) = await SourceWithAlpha();
        var file = Export(source, id);
        var target = await NewComputer("target");
        var result = await target.Engine.ImportTeamAsync(file, null, Ct);
        Assert.Equal("Alpha", result.Name);
        Assert.Contains(result.Needs, n => n.Contains("API_TOKEN", StringComparison.Ordinal));
    }
}
