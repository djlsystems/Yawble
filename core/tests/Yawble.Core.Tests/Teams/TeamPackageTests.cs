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
public partial class TeamPackageTests : IDisposable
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

    private Task<Computer> NewComputer(string name, bool pooled = false)
    {
        NoNetworkReach.Answer();
        return NewComputerCore(name, pooled);
    }

    private async Task<Computer> NewComputerCore(string name, bool pooled)
    {
        var root = Path.Combine(_dir, name);
        Directory.CreateDirectory(root);
        var db = new TempDb(pooled);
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
    private async Task<(Computer Source, long TeamId)> SourceWithAlpha(bool pooled = false)
    {
        var pc = await NewComputer("source", pooled);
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

    /// <summary>An export of everything (homes and transcripts too): these tests are about the package's mechanics, not the profile.</summary>
    private string Export(Computer source, long teamId, string name = "alpha.yawble-team")
    {
        var file = Path.Combine(_dir, name);
        source.Engine.ExportTeamAsync(teamId, file, Ct, ExportOptions.Everything).GetAwaiter().GetResult();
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

    private const string HeadsThatDifferFromTheirMessages = """
        SELECT count(*) FROM deliverable_heads h JOIN (
            SELECT correlation_id AS id, max(seq) AS top,
                   max(CASE WHEN type IN ('deliverable.completed', 'deliverable.closed', 'deliverable.expired') THEN seq END) AS ended,
                   max(CASE WHEN type LIKE 'agent.instruction.%' THEN seq END) AS told,
                   min(CASE WHEN instr(source, '/') > 0 THEN seq END) AS member
            FROM messages GROUP BY correlation_id) m ON m.id = h.id
        WHERE h.max_seq IS NOT m.top OR h.last_end IS NOT m.ended OR h.last_instr IS NOT m.told OR h.first_member IS NOT m.member;
        """;
    private const string OriginsOutsideTheirDeliverable =
        "SELECT count(*) FROM messages m WHERE m.origin_seq IS NOT NULL AND NOT EXISTS (SELECT 1 FROM messages o WHERE o.seq = m.origin_seq AND o.correlation_id = m.correlation_id);";

    /// <summary>
    /// Alpha with one ended and one open deliverable, imported on a computer whose own messages already use those numbers, so
    /// every message of the team gets a new one.
    /// </summary>
    private async Task<(Computer Target, long TeamId)> AlphaWithAnEndedDeliverable_Imported()
    {
        var (target, id, _) = await AlphaImported_WithItsFile();
        return (target, id);
    }

    private async Task<(Computer Target, long TeamId, string File)> AlphaImported_WithItsFile()
    {
        var (source, id) = await SourceWithAlpha();
        var messages = new BusStore(source.Db.ConnectionString);
        var root = messages.Append(new NewMessage("agent.instruction.Alpha/Ada", "{\"text\":\"do it\"}", "person"));
        var said = messages.Append(new NewMessage("agent.progress", "{}", "Alpha/Ada", root.Seq));
        messages.Append(new NewMessage(MessageTypes.DeliverableCompleted, "{}", "Alpha/Manager", said.Seq));
        messages.Append(new NewMessage("agent.instruction.Alpha/Ada", "{\"text\":\"and this\"}", "person"));
        source.Exec("INSERT INTO run_records (run_key, team, team_id, member, cli, kind, backend, started_at) VALUES ('r-one', 'Alpha', $t, 'Ada', 'claude', 'headless', 'fake', 't');", ("$t", id));
        var file = Export(source, id);
        var target = await NewComputer("target");
        await target.Engine.CreateTeamAsync("Local", ct: Ct);
        await target.Engine.AddMemberAsync("Local", "Bob", ct: Ct);
        for (var i = 0; i < 20; i++) await target.Engine.PersonTellAsync("Local", "Bob", "work here " + i, ct: Ct);
        target.Exec("INSERT OR REPLACE INTO board_cursor (id, seq) VALUES (1, (SELECT max(seq) FROM messages));");
        return (target, (await target.Engine.ImportTeamAsync(file, null, Ct)).TeamId, file);
    }

    [Fact]
    public async Task AnImportedDeliverable_PointsAtItsOwnMessages_AndTheListReadsWhichHaveEnded()
    {
        var (target, id) = await AlphaWithAnEndedDeliverable_Imported();

        Assert.Equal(0, target.Scalar(HeadsThatDifferFromTheirMessages));
        Assert.Equal(0, target.Scalar(OriginsOutsideTheirDeliverable));
        var heads = new BusStore(target.Db.ConnectionString).DeliverableHeads();
        var ended = Assert.Single(heads, h => h.Ended);
        Assert.Equal(id, target.Scalar("SELECT team_id FROM deliverable_heads WHERE id = $d;", ("$d", ended.Id)));
        Assert.Equal((MessageTypes.DeliverableCompleted, "Alpha/Ada"), (ended.EndType, ended.FirstMemberSource));
    }

    /// <summary>Deletes the imported team, its waiting work gone first (a team with work waiting is not deleted).</summary>
    private static async Task DeleteAlpha(Computer pc, long id)
    {
        pc.Exec("DELETE FROM run_queue WHERE member_id IN (SELECT id FROM members WHERE team_id = $t);", ("$t", id));
        pc.Exec("DELETE FROM pending_deliveries WHERE subscriber LIKE 'Alpha/%';");
        var folder = Path.Combine(pc.Teams, pc.Text("SELECT folder FROM teams WHERE id = $t;", ("$t", id))!);
        await pc.Engine.DeleteTeamAsync("Alpha", Ct);
        TestFiles.DeleteTree(folder); // the app's repositories service does it; there is none here
    }

    /// <summary>
    /// A team moved here, deleted, and moved here again: the deleted team's messages stay in the history under its id, so the new one
    /// must not get that id (their numbers would collide, and it would take over the old rows).
    /// </summary>
    [Fact]
    public async Task ATeamImportedAgain_AfterItWasDeleted_GetsAnIdNoTeamHadBefore()
    {
        var (target, first, file) = await AlphaImported_WithItsFile();
        await DeleteAlpha(target, first);
        Assert.NotEqual(0, target.Scalar("SELECT count(*) FROM messages WHERE team_id = $t;", ("$t", first)));
        var old = target.Scalar("SELECT count(*) FROM messages WHERE team_id = $t;", ("$t", first));

        var again = await target.Engine.ImportTeamAsync(file, null, Ct);

        // The run's record is here twice, each under its own team and key: the first keeps the one it had.
        Assert.Equal("r-one", target.Text("SELECT run_key FROM run_records WHERE team_id = $t;", ("$t", first)));
        Assert.StartsWith("r-", target.Text("SELECT run_key FROM run_records WHERE team_id = $t AND run_key <> 'r-one';", ("$t", again.TeamId)));
        Assert.True(again.TeamId > first, $"{again.TeamId} was used before (the first was {first})");
        Assert.Equal(old, target.Scalar("SELECT count(*) FROM messages WHERE team_id = $t;", ("$t", first)));
        Assert.Equal(1, new BusStore(target.Db.ConnectionString).DeliverableHeads()
            .Count(h => h.Ended && target.Scalar("SELECT team_id FROM deliverable_heads WHERE id = $d;", ("$d", h.Id)) == again.TeamId));
    }

    [Fact]
    public async Task Migration0131_PutsRightTheNumbersAnEarlierImportLeft_AndOneBadRowNeverFailsTheList()
    {
        var (target, id) = await AlphaWithAnEndedDeliverable_Imported();
        // The imported team is paused, so its rows stand still; the computer's own team goes on working meanwhile.
        string All() => target.Text("SELECT group_concat(id || ':' || max_seq || ':' || ifnull(last_end, '-') || ':' || ifnull(last_instr, '-') || ':' || ifnull(first_member, '-'), ' ') FROM (SELECT * FROM deliverable_heads WHERE team_id = $t ORDER BY id);", ("$t", id))
            + " | " + target.Text("SELECT group_concat(seq || ':' || ifnull(origin_seq, '-'), ' ') FROM (SELECT * FROM messages WHERE team_id = $t ORDER BY seq);", ("$t", id));
        var right = All();
        // As the import left them: the old computer's numbers, 5000 lower than the new ones would be, so none of them is a message here.
        target.Exec("UPDATE deliverable_heads SET max_seq = max_seq + 5000, last_end = last_end + 5000, last_instr = last_instr + 5000, first_member = first_member + 5000 WHERE team_id = $t;", ("$t", id));
        target.Exec("UPDATE messages SET origin_seq = origin_seq + 5000 WHERE team_id = $t AND origin_seq IS NOT NULL;", ("$t", id));
        Assert.NotEqual(0, target.Scalar(HeadsThatDifferFromTheirMessages));

        // One row that points nowhere does not fail the list of every team's deliverables.
        var heads = new BusStore(target.Db.ConnectionString).DeliverableHeads();
        Assert.Contains(heads, h => !h.Ended);
        var ended = Assert.Single(heads, h => h.Ended);
        Assert.Null(ended.EndType);
        Assert.Equal(ended.Last, ended.EndAt);

        target.Exec("DELETE FROM schema_migrations WHERE name = '0131_imported_message_numbers';");
        SchemaMigrator.Migrate(target.Db.ConnectionString);
        Assert.Equal(right, All());
        Assert.Equal(0, target.Scalar(HeadsThatDifferFromTheirMessages));
        Assert.Equal(0, target.Scalar(OriginsOutsideTheirDeliverable));
    }

    /// <summary>
    /// Every whole-number column of a table a package carries is either renumbered on import or listed here as not an id, so a new
    /// column that holds one cannot be forgotten.
    /// </summary>
    [Fact]
    public void EveryNumberNamedLikeAMessage_IsRenumberedOnImport()
    {
        using var db = new TempDb();
        using var c = Db.Open(db.ConnectionString);
        var (carried, _) = TeamPackageSchema.Plan(c);
        // run_items.seq counts a run's own items.
        var notMessages = new HashSet<string> { "run_items.seq" };
        var forgotten = carried
            .SelectMany(t => t.Columns.Where(n => n is "seq" or "last_end" or "last_instr" or "first_member" || n.EndsWith("_seq", StringComparison.Ordinal))
                .Where(n => !t.Spaces.ContainsKey(n)).Select(n => $"{t.Name}.{n}"))
            .Where(n => !notMessages.Contains(n)).ToList();
        Assert.Empty(forgotten);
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
            TeamPackage.SuggestedFileName("ENG", "Yawble/Team", new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero), new ZoneClock(TimeZoneInfo.Utc)));
    }

    private sealed class ZoneClock(TimeZoneInfo zone) : TimeProvider
    {
        public override TimeZoneInfo LocalTimeZone => zone;
    }

    [Fact]
    public void TheSuggestedFileName_UsesTheLocalDay_AroundLocalMidnight()
    {
        var utcPlus10 = TimeZoneInfo.CreateCustomTimeZone("plus10", TimeSpan.FromHours(10), "plus10", "plus10");
        var utcMinus5 = TimeZoneInfo.CreateCustomTimeZone("minus5", TimeSpan.FromHours(-5), "minus5", "minus5");
        var instant = new DateTimeOffset(2026, 12, 17, 20, 0, 0, TimeSpan.Zero); // 06:00 on the 18th at +10, 15:00 on the 17th at -5
        Assert.Equal("ENG-T-2026-12-18.yawble-team", TeamPackage.SuggestedFileName("ENG", "T", instant, new ZoneClock(utcPlus10)));
        Assert.Equal("ENG-T-2026-12-17.yawble-team", TeamPackage.SuggestedFileName("ENG", "T", instant, new ZoneClock(utcMinus5)));
        var justBefore = new DateTimeOffset(2026, 12, 17, 4, 59, 59, TimeSpan.Zero); // 23:59:59 on the 16th at -5
        var atMidnight = new DateTimeOffset(2026, 12, 17, 5, 0, 0, TimeSpan.Zero);
        Assert.Equal("ENG-T-2026-12-16.yawble-team", TeamPackage.SuggestedFileName("ENG", "T", justBefore, new ZoneClock(utcMinus5)));
        Assert.Equal("ENG-T-2026-12-17.yawble-team", TeamPackage.SuggestedFileName("ENG", "T", atMidnight, new ZoneClock(utcMinus5)));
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
        // The team's backlog, the scripts it uses and the goals of its deliverables travel; the rest of the computer's do not.
        Assert.Contains("backlog_items", names);
        Assert.Contains("scripts", names);
        Assert.Contains("goals", names);
        Assert.DoesNotContain(skipped, s => s.Table is "scripts" or "goals" or "backlog_items");
        Assert.Contains(skipped, s => s.Table == "backlog_dispatches");
        // Nothing of the Concierge travels.
        Assert.DoesNotContain(names, n => n.StartsWith("concierge_", StringComparison.Ordinal));
        // Every id column of a carried table is in a space the owner of which is carried, or has no space.
        foreach (var t in carried) foreach (var space in t.Spaces.Values) Assert.Contains(carried, x => x.Name == TeamPackageSchema.Owner(space).Table);
    }

    /// <summary>A source team with two transcript files, exported, and a target with a transcripts folder of its own for another team.</summary>
    private async Task<(string File, Computer Target, string Temp)> ImportSetup()
    {
        var (source, id) = await SourceWithAlpha();
        var run = Path.Combine(source.Root, "data", "transcripts", "Alpha", "run1");
        Directory.CreateDirectory(run);
        File.WriteAllText(Path.Combine(run, "a.txt"), "a");
        File.WriteAllText(Path.Combine(run, "b.txt"), "b");
        var file = Export(source, id);
        var target = await NewComputer("target");
        var temp = Path.Combine(_dir, "temp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        return (file, target, temp);
    }

    private static ImportContext ContextOf(Computer target, string temp, Action<string, int>? progress, CancellationToken? cancel = null) => new()
    {
        AppRoot = target.Root,
        DataDir = Path.Combine(target.Root, "data"),
        BranchPartRefusal = _ => null,
        KeyTaken = _ => false,
        FolderTaken = _ => false,
        Bundler = target.Git,
        BackupDir = Path.Combine(target.Root, "data", "backups"),
        TempDir = temp,
        Progress = progress,
        Cancel = cancel ?? Ct,
    };

    private static void AssertNothingLeft(Computer target, string temp, long rows)
    {
        Assert.Equal(rows, target.Scalar("SELECT (SELECT count(*) FROM teams) + (SELECT count(*) FROM members) + (SELECT count(*) FROM messages) + (SELECT count(*) FROM board_cards);"));
        Assert.False(Directory.Exists(target.Teams), "no teams folder");
        Assert.False(Directory.Exists(Path.Combine(target.Root, "data", "transcripts")), "no transcripts folder");
        Assert.False(Directory.Exists(Path.Combine(target.Root, "data", "backups")), "no backup folder");
        Assert.Empty(Directory.GetFileSystemEntries(temp));
    }

    private const string Rows = "SELECT (SELECT count(*) FROM teams) + (SELECT count(*) FROM members) + (SELECT count(*) FROM messages) + (SELECT count(*) FROM board_cards);";

    // Each point the import can fail at: the step's name and which of its reports fails (files report once before and once per file).
    [Theory]
    [InlineData("checking", 1)]
    [InlineData("staging", 1)]
    [InlineData("rows", 1)]
    [InlineData("preparing", 1)]
    [InlineData("files", 1)]
    [InlineData("files", 3)]
    [InlineData("files", 5)]
    [InlineData("repositories", 1)]
    [InlineData("repositories", 2)]
    [InlineData("finishing", 1)]
    [InlineData("merging", 1)]
    public async Task AFailureAtAnyStep_LeavesNoRow_NoFolder_NoTranscripts_NoBackup_AndNoStagingFolder(string failAt, int occurrence)
    {
        var (file, target, temp) = await ImportSetup();
        var rowsBefore = target.Scalar(Rows);
        var seen = 0;
        var ctx = ContextOf(target, temp, (step, _) =>
        {
            if (step == failAt && ++seen == occurrence) throw new IOException("injected failure at " + failAt);
        });

        Assert.Throws<IOException>(() => TeamPackageImport.Apply(file, target.Db.ConnectionString, null, ctx));

        Assert.Equal(occurrence, seen);
        AssertNothingLeft(target, temp, rowsBefore);
    }

    [Theory]
    [InlineData("files", 5)]
    [InlineData("repositories", 2)]
    [InlineData("merging", 1)]
    public async Task ACancelAtAStep_RemovesWhatTheImportMade(string cancelAt, int occurrence)
    {
        var (file, target, temp) = await ImportSetup();
        var rowsBefore = target.Scalar(Rows);
        using var cts = new CancellationTokenSource();
        var seen = 0;
        var ctx = ContextOf(target, temp, (step, _) =>
        {
            if (step == cancelAt && ++seen == occurrence) cts.Cancel();
        }, cts.Token);

        Assert.ThrowsAny<OperationCanceledException>(() => TeamPackageImport.Apply(file, target.Db.ConnectionString, null, ctx));

        AssertNothingLeft(target, temp, rowsBefore);
    }

    /// <summary>Copies the package and sets the manifest's team uid to <paramref name="uid"/> (null: the property is removed).</summary>
    private string WithUid(string file, JsonNode? uid, string name)
    {
        var copy = Path.Combine(_dir, name + ".yawble-team");
        File.Copy(file, copy);
        using var zip = ZipFile.Open(copy, ZipArchiveMode.Update);
        JsonNode manifest;
        using (var reader = new StreamReader(zip.GetEntry("manifest.json")!.Open())) manifest = JsonNode.Parse(reader.ReadToEnd())!;
        var team = (JsonObject)manifest["team"]!;
        team.Remove("uid");
        if (uid is not null) team["uid"] = uid;
        zip.GetEntry("manifest.json")!.Delete();
        using var w = new StreamWriter(zip.CreateEntry("manifest.json").Open());
        w.Write(manifest.ToJsonString());
        return copy;
    }

    public static TheoryData<string> BadUids => new() { "absent", "empty", "malformed", "number", "object" };

    private string BadUidFile(string file, string kind) => WithUid(file, kind switch
    {
        "absent" => null,
        "empty" => JsonValue.Create(""),
        "malformed" => JsonValue.Create("not-a-guid"),
        "number" => JsonValue.Create(42),
        _ => new JsonObject { ["x"] = 1 },
    }, "baduid-" + kind);

    [Theory]
    [MemberData(nameof(BadUids))]
    public async Task APackageWithoutAUsableTeamUid_IsBlockedAsBadFile_ByThePreview(string kind)
    {
        var (file, target, _) = await ImportSetup();
        var bad = BadUidFile(file, kind);

        var preview = await target.Engine.ImportPreviewAsync(bad, null, Ct);

        Assert.False(preview.CanImport);
        var issue = Assert.Single(preview.Issues, i => i.Blocking);
        Assert.Equal("bad_file", issue.Code);
    }

    [Theory]
    [MemberData(nameof(BadUids))]
    public async Task APackageWithoutAUsableTeamUid_IsRefusedByApply_BeforeAnythingIsStaged(string kind)
    {
        var (file, target, temp) = await ImportSetup();
        var rowsBefore = target.Scalar(Rows);
        var bad = BadUidFile(file, kind);

        var refusal = Assert.Throws<PackageRefusal>(() => TeamPackageImport.Apply(bad, target.Db.ConnectionString, null, ContextOf(target, temp, null)));

        Assert.Equal("bad_file", refusal.Code);
        AssertNothingLeft(target, temp, rowsBefore);
    }

    [Fact]
    public async Task AFailedImport_KeepsWhatWasAlreadyInATranscriptsFolderOfTheSameName()
    {
        var (file, target, temp) = await ImportSetup();
        var mine = Path.Combine(target.Root, "data", "transcripts", "Alpha", "older");
        Directory.CreateDirectory(mine);
        File.WriteAllText(Path.Combine(mine, "keep.txt"), "keep");
        var seen = 0;
        var ctx = ContextOf(target, temp, (step, _) =>
        {
            if (step == "files" && ++seen == 5) throw new IOException("disk full");
        });

        Assert.Throws<IOException>(() => TeamPackageImport.Apply(file, target.Db.ConnectionString, null, ctx));

        Assert.Equal("keep", File.ReadAllText(Path.Combine(mine, "keep.txt")));
        Assert.Equal(["older"], Directory.GetDirectories(Path.Combine(target.Root, "data", "transcripts", "Alpha")).Select(Path.GetFileName).ToArray());
        Assert.False(Directory.Exists(target.Teams));
    }

    [Fact]
    public async Task AFailedRestoreOfARepository_ThroughTheEngine_LeavesNothing_AndTheProgressSaysFailed()
    {
        var (file, target, temp) = await ImportSetup();
        var rowsBefore = target.Scalar(Rows);
        var seen = new List<PackageProgress>();
        target.Engine.PackageProgressChanged += seen.Add;
        target.Git.FailRestore = true;

        await Assert.ThrowsAnyAsync<Exception>(() => target.Engine.ImportTeamAsync(file, null, Ct));

        Assert.Equal(rowsBefore, target.Scalar(Rows));
        Assert.False(Directory.Exists(target.Teams));
        Assert.False(Directory.Exists(Path.Combine(target.Root, "data", "transcripts")));
        Assert.Equal("failed", target.Engine.PackageProgressNow!.Step);
        Assert.All(seen, p => Assert.Equal("import", p.Op));
        Assert.Contains(seen, p => p.Step == "repositories");
        Assert.DoesNotContain(seen, p => p.Step == "done");
        _ = temp;
    }

    [Fact]
    public async Task Import_ReportsItsStepsWithRisingPercent_AndEndsAtDone()
    {
        var (file, target, temp) = await ImportSetup();
        var seen = new List<PackageProgress>();
        target.Engine.PackageProgressChanged += seen.Add;
        Assert.Null(target.Engine.PackageProgressNow);

        await target.Engine.ImportTeamAsync(file, null, Ct);

        Assert.Equal(["checking", "staging", "rows", "preparing", "files", "repositories", "finishing", "merging", "done"], seen.Select(p => p.Step).Distinct().ToArray());
        Assert.Equal(seen.Select(p => p.Percent).OrderBy(n => n).ToArray(), seen.Select(p => p.Percent).ToArray());
        Assert.Equal(new PackageProgress("import", "done", 100), target.Engine.PackageProgressNow);
        _ = temp;
    }

    [Fact]
    public async Task Export_ReportsItsStepsWithRisingPercent_AndEndsAtDone_AndAFailureEndsAsFailed()
    {
        var (source, id) = await SourceWithAlpha();
        var seen = new List<PackageProgress>();
        source.Engine.PackageProgressChanged += seen.Add;

        Export(source, id);

        Assert.Equal(["pausing", "rows", "files", "repositories", "manifest", "done"], seen.Select(p => p.Step).Distinct().ToArray());
        Assert.All(seen, p => Assert.Equal("export", p.Op));
        Assert.Equal(seen.Select(p => p.Percent).OrderBy(n => n).ToArray(), seen.Select(p => p.Percent).ToArray());
        Assert.Equal(100, source.Engine.PackageProgressNow!.Percent);

        source.Engine.TeamBundler = new ThrowingBundler();
        await Assert.ThrowsAsync<BusRefusal>(() => source.Engine.ExportTeamAsync(id, Path.Combine(_dir, "bad.yawble-team"), Ct));
        Assert.Equal("failed", source.Engine.PackageProgressNow!.Step);
        Assert.False(File.Exists(Path.Combine(_dir, "bad.yawble-team.partial")));
    }

    [Fact]
    public async Task AnExportCancelledMidWay_LeavesNoFile_AndSaysCancelled()
    {
        var (source, id) = await SourceWithAlpha();
        using var cts = new CancellationTokenSource();
        source.Engine.PackageProgressChanged += p => { if (p.Step == "files") cts.Cancel(); };
        var dest = Path.Combine(_dir, "cancelled.yawble-team");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.Engine.ExportTeamAsync(id, dest, cts.Token));

        Assert.False(File.Exists(dest));
        Assert.False(File.Exists(dest + ".partial"));
        Assert.Equal("cancelled", source.Engine.PackageProgressNow!.Step);
    }

    [Fact]
    public async Task ABoardThatLagsBehindTheTargetsOwnMessages_IsNotMoved_ABoardAtTheHead_PassesTheImport()
    {
        var (source, id) = await SourceWithAlpha();
        var file = Export(source, id);
        var target = await NewComputer("target");
        await target.Engine.CreateTeamAsync("Beta", ct: Ct);
        await target.Engine.AddMemberAsync("Beta", "Bob", ct: Ct);
        await target.Engine.PersonTellAsync("Beta", "Bob", "work", ct: Ct);
        var head = target.Scalar("SELECT max(seq) FROM messages;");
        Assert.True(head >= 1);

        // The board has read up to just before the target's last messages: it still has them to read, so the cursor stays.
        var lag = head - 1;
        target.Exec("INSERT OR REPLACE INTO board_cursor (id, seq) VALUES (1, $s);", ("$s", lag));
        var first = await target.Engine.ImportTeamAsync(file, null, Ct);
        Assert.Equal(lag, target.Scalar("SELECT seq FROM board_cursor;"));
        Assert.True(target.Scalar("SELECT max(seq) FROM messages WHERE team_id = $t;", ("$t", first.TeamId)) > lag);

        // A board at the head of the target's messages moves past the imported ones, to the last message there is.
        var (source2, id2) = await SourceWithAlpha2();
        var file2 = Export(source2, id2, "gamma.yawble-team");
        var headNow = target.Scalar("SELECT max(seq) FROM messages;");
        target.Exec("UPDATE board_cursor SET seq = $s;", ("$s", headNow));
        var second = await target.Engine.ImportTeamAsync(file2, null, Ct);
        Assert.Equal(target.Scalar("SELECT max(seq) FROM messages;"), target.Scalar("SELECT seq FROM board_cursor;"));
        Assert.True(target.Scalar("SELECT count(*) FROM messages WHERE team_id = $t;", ("$t", second.TeamId)) >= 1);

        // With no cursor row at all the import makes none: the imported range alone keeps the board off what came in.
        target.Exec("DELETE FROM board_cursor;");
        var (source3, id3) = await SourceWithAlpha2("Delta");
        var third = await target.Engine.ImportTeamAsync(Export(source3, id3, "delta.yawble-team"), null, Ct);
        Assert.Equal(0, target.Scalar("SELECT count(*) FROM board_cursor;"));

        // Every imported message is in a range, and none of the target's own is.
        var ranges = new Yawble.Core.Board.BoardStore(target.Db.ConnectionString).Imported();
        Assert.Equal(3, ranges.Count);
        bool Passed(long seq) => ranges.Any(r => seq >= r.First && seq <= r.Last);
        foreach (var team in new[] { first.TeamId, second.TeamId, third.TeamId })
            Assert.True(Passed(target.Scalar("SELECT min(seq) FROM messages WHERE team_id = $t;", ("$t", team)))
                && Passed(target.Scalar("SELECT max(seq) FROM messages WHERE team_id = $t;", ("$t", team))));
        Assert.False(Passed(head));
    }

    private async Task<(Computer Source, long TeamId)> SourceWithAlpha2(string name = "Gamma")
    {
        var pc = await NewComputer("source-" + name);
        var id = await pc.Engine.CreateTeamAsync(name, ct: Ct);
        await pc.Engine.AddMemberAsync(name, "Eve", ct: Ct);
        await pc.Engine.PersonTellAsync(name, "Eve", "start", ct: Ct);
        return (pc, id);
    }

    [Fact]
    public async Task TheStricterBranchPartCheck_StaysOnImport_ForAnyTeamOnThisComputer_ArchivedOnesToo()
    {
        var (source, id) = await SourceWithAlpha();
        var file = Export(source, id);
        var target = await NewComputer("target");
        await target.Engine.CreateTeamAsync("Alpha-", ct: Ct);
        await target.Engine.ArchiveTeamAsync("Alpha-", Ct);

        var preview = await target.Engine.ImportPreviewAsync(file, null, Ct);

        Assert.Contains(preview.Issues, i => i.Code == "branch_part_taken" && i.Blocking);
        var refused = await Assert.ThrowsAsync<BusRefusal>(() => target.Engine.ImportTeamAsync(file, null, Ct));
        Assert.Equal("branch_part_taken", refused.Code);
        Assert.Equal(1, target.Scalar("SELECT count(*) FROM teams;"));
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
