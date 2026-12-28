using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Sandboxing;
using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Policy;
using Yawble.Core.Ui.Routes;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>teams.dataDiagnostics (a team's rows by data group, its folder by kind of file, per member) and teams.dataCleanup.</summary>
public class TeamDataDiagnosticsTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-datadiag-").FullName;
    private readonly List<IDisposable> _dbs = [];

    public void Dispose()
    {
        foreach (var d in _dbs) d.Dispose();
        try { TestFiles.DeleteTree(_dir); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static void Put(string path, int bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, new string('x', bytes));
    }

    private sealed class Disposer(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    private sealed record Rig(BusEngine Engine, TempDb Db, string Root, MemberRunFlags Flags, HashSet<string> Registry);

    private async Task<Rig> NewComputer()
    {
        var root = Path.Combine(_dir, "app");
        Directory.CreateDirectory(root);
        var db = new TempDb();
        var flags = new MemberRunFlags();
        var registry = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var engine = new BusEngine(new BusStore(db.ConnectionString) { AppDataRoot = root }, new ScriptedRunner(),
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false })
        {
            ProfileCleanup = new RunProfileCleanup(new DiskProfileFiles(), TimeProvider.System, (t, m) => registry.Contains(t + "/" + m), flags),
        };
        await engine.StartAsync(Ct);
        _dbs.Add(db);
        _dbs.Add(new Disposer(() => engine.DisposeAsync().AsTask().GetAwaiter().GetResult()));
        return new Rig(engine, db, root, flags, registry);
    }

    private static string TeamRoot(Rig rig, long id)
    {
        using var c = Db.Open(rig.Db.ConnectionString);
        return Path.Combine(rig.Root, "teams", c.ScalarString("SELECT folder FROM teams WHERE id = $id;", ("$id", id))!);
    }

    private static void Card(Rig rig, long teamId, string team, string title)
    {
        using var c = Db.Open(rig.Db.ConnectionString);
        using var cmd = c.Command("INSERT INTO board_cards (team, team_id, title, created_at, updated_at) VALUES ($n, $t, $title, 't', 't');",
            ("$n", team), ("$t", teamId), ("$title", title));
        cmd.ExecuteNonQuery();
    }

    /// <summary>A home with one of every kind, sizes chosen so each sum is distinct.</summary>
    private static void FillMember(string teamRoot, string member)
    {
        var m = Path.Combine(teamRoot, "members", member);
        var home = Path.Combine(m, "home");
        Put(Path.Combine(m, "repo", "f.cs"), 7);
        Put(Path.Combine(m, "tmp", "x"), 4);
        Put(Path.Combine(home, "wt1", "a"), 11);
        Put(Path.Combine(home, "t", "b"), 2);
        Put(Path.Combine(home, "AppData", "Local", "Packages", "sandbox.abc", "p"), 13);
        Put(Path.Combine(home, "AppData", "Local", "Packages", "other", "q"), 1);
        Put(Path.Combine(home, "yt", "old", "z"), 17);
        Put(Path.Combine(home, ".nuget", "packages", "a.dll"), 19);
        Put(Path.Combine(home, "proj", "a.csproj"), 1);
        Put(Path.Combine(home, "proj", "bin", "b.dll"), 23);
        Put(Path.Combine(home, "big", "f"), 40);
        Put(Path.Combine(home, ".claude", "settings.json"), 2);
    }

    [Fact]
    public void TheFileKinds_SumEachKind_AndListTheLargestOtherFolders()
    {
        var root = Path.Combine(_dir, "team");
        Put(Path.Combine(root, "documents", "a.md"), 3);
        Put(Path.Combine(root, "shared.git", "team.bundle"), 5);
        Put(Path.Combine(root, "shared", "x.git", "team.bundle"), 6);
        FillMember(root, "Ada");

        var m = TeamDataDiagnostics.MeasureFolder(root, ["Ada", "Bo"], name => name == "Bo", Ct);

        var kinds = m.Files.ToDictionary(f => f.Kind);
        Assert.Equal(TeamDataDiagnostics.FileKinds, m.Files.Select(f => f.Kind));
        Assert.Equal((3L, 1L), (kinds["documents"].Bytes, kinds["documents"].Count));
        Assert.Equal((11L, 2L), (kinds["bundles"].Bytes, kinds["bundles"].Count));
        Assert.Equal((7L, 1L), (kinds["clones"].Bytes, kinds["clones"].Count));
        Assert.Equal((13L, 2L), (kinds["worktrees"].Bytes, kinds["worktrees"].Count));
        Assert.Equal((13L, 1L), (kinds["profiles"].Bytes, kinds["profiles"].Count));
        Assert.Equal((17L, 1L), (kinds["temp"].Bytes, kinds["temp"].Count));
        Assert.Equal((19L, 1L), (kinds["toolCaches"].Bytes, kinds["toolCaches"].Count));
        Assert.Equal((23L, 1L), (kinds["buildOutput"].Bytes, kinds["buildOutput"].Count));
        // Other: Packages/other/q 1, proj/a.csproj 1, big 40, .claude 2, the member's tmp folder 4.
        Assert.Equal((48L, 5L), (kinds["otherHome"].Bytes, kinds["otherHome"].Count));
        Assert.Equal(
            [("members/Ada/home/big", 40L), ("members/Ada/tmp", 4L), ("members/Ada/home/.claude", 2L), ("members/Ada/home/AppData", 1L), ("members/Ada/home/proj", 1L)],
            kinds["otherHome"].Largest.Select(l => (l.Path, l.Bytes)));
        Assert.All(m.Files.Where(f => f.Kind != "otherHome"), f => Assert.Empty(f.Largest));

        var ada = Assert.Single(m.Members, x => x.Member == "Ada");
        Assert.Equal(new DataMemberSize("Ada", false, 129, 7, 13, 13, 17, false, 140), ada);
        Assert.Equal(new DataMemberSize("Bo", true, 0, 0, 0, 0, 0, false, 0),Assert.Single(m.Members, x => x.Member == "Bo"));
    }

    [Fact]
    public void TheLargestList_SaysMember_Removable_Kept_AndTheTotalADeletionRemoves()
    {
        var root = Path.Combine(_dir, "team");
        FillMember(root, "Ada");
        Put(Path.Combine(root, "members", "Ada", "home", ".claude.json"), 6);
        Put(Path.Combine(root, "members", "Ada", "home", "Notes"), 1);

        var largest = TeamDataDiagnostics.MeasureFolder(root, ["Ada"], _ => false, Ct).Files.Single(f => f.Kind == "otherHome").Largest;

        DataPathSize Of(string path) => largest.Single(l => l.Path == path);
        // A plain folder: removable, nothing kept, the total is its bytes.
        Assert.Equal(new DataPathSize("members/Ada/home/big", 40, "Ada", true, null, 40), Of("members/Ada/home/big"));
        // AppData holds a profile (13) that the profiles kind counts: bytes leave it out, the total does not, and it is kept.
        Assert.Equal(new DataPathSize("members/Ada/home/AppData", 1, "Ada", false, "sign-in", 14), Of("members/Ada/home/AppData"));
        // A project with build output (23) under another kind.
        Assert.Equal(new DataPathSize("members/Ada/home/proj", 1, "Ada", true, null, 24), Of("members/Ada/home/proj"));
        Assert.Equal(new DataPathSize("members/Ada/home/.claude", 2, "Ada", false, "sign-in", 2), Of("members/Ada/home/.claude"));
        Assert.Equal(new DataPathSize("members/Ada/home/.claude.json", 6, "Ada", false, "sign-in", 6), Of("members/Ada/home/.claude.json"));
        // Not an entry of the home: named after its member, never removable and not a sign-in.
        Assert.Equal(new DataPathSize("members/Ada/tmp", 4, "Ada", false, null, 4), Of("members/Ada/tmp"));
        Assert.All(largest, l => Assert.True(l.TotalBytes >= l.Bytes));
    }

    [Fact]
    public void TheLargestJson_HasTheContractsFieldNames_AndANullMemberAndKept()
    {
        var kind = new DataFileKind("otherHome", 3, 1, [new DataPathSize("x", 3), new DataPathSize("members/Ada/home/AppData", 1, "Ada", false, "sign-in", 14)]);
        var report = new TeamDataReport(1, DateTimeOffset.UnixEpoch, [], [kind], [], [], [], []);

        var largest = TeamRoutes.DataReportJson(report)["files"]![0]!["largest"]!.AsArray();

        Assert.Equal(["path", "bytes", "member", "removable", "kept", "totalBytes"], largest[0]!.AsObject().Select(p => p.Key));
        Assert.Null(largest[0]!["member"]);
        Assert.Null(largest[0]!["kept"]);
        Assert.False(largest[0]!["removable"]!.GetValue<bool>());
        Assert.Equal(3L, largest[0]!["totalBytes"]!.GetValue<long>());
        Assert.Equal("sign-in", largest[1]!["kept"]!.GetValue<string>());
        Assert.Equal(14L, largest[1]!["totalBytes"]!.GetValue<long>());
        Assert.Equal("Ada", largest[1]!["member"]!.GetValue<string>());
    }

    [Fact]
    public void TheEssentialsPieces_AreTheDocumentsAndEachRepository_LargestFirst_AndAddUpToTheEstimate()
    {
        var root = Path.Combine(_dir, "team");
        Put(Path.Combine(root, "documents", "report.md"), 10);
        Put(Path.Combine(root, "documents", "specs", "a.md"), 30);
        Put(Path.Combine(root, "documents", "specs", "deep", "b.md"), 5);
        for (var i = 1; i <= 6; i++) Put(Path.Combine(root, "documents", $"d{i}", "f"), i);
        Put(Path.Combine(root, "documents", "my.token"), 99);
        var big = Path.Combine(_dir, "repos", "big");
        var small = Path.Combine(_dir, "repos", "small");
        Put(Path.Combine(big, ".git", "pack", "p"), 100);
        Put(Path.Combine(big, "f"), 20);
        Put(Path.Combine(small, "f"), 7);
        var source = new ExportSource(root, null, [new PackageRepo("small", "main", small), new PackageRepo("big", "main", big)]);

        var (estimate, pieces) = TeamPackage.EstimateByPiece(source, Ct, ExportOptions.Essentials);

        Assert.Equal(["repo:big", "documents", "repo:small"], pieces.Select(p => p.Key));
        Assert.Equal(["Repository big", "Documents", "Repository small"], pieces.Select(p => p.Label));
        Assert.Equal([120L, 10 + 35 + 21, 7L], pieces.Select(p => p.Bytes));
        Assert.Equal(estimate.Bytes, pieces.Sum(p => p.Bytes));
        Assert.Equal(estimate.Bytes, TeamPackage.Estimate(source, Ct, ExportOptions.Essentials).Bytes);
        Assert.Empty(pieces[0].Detail);
        Assert.Empty(pieces[2].Detail);
        // The documents' five largest top-level entries, a folder counted whole; the credential-looking file is not carried.
        Assert.Equal([("specs", 35L), ("report.md", 10L), ("d6", 6L), ("d5", 5L), ("d4", 4L)], pieces[1].Detail.Select(d => (d.Label, d.Bytes)));
    }

    [Fact]
    public void ThePieces_AlwaysHoldTheDocuments_EvenWhenEmpty_AndTheNotCountedAreTheRowsOnlyIncludes()
    {
        var source = new ExportSource(Path.Combine(_dir, "none"), null, []);

        var (estimate, pieces) = TeamPackage.EstimateByPiece(source, Ct, ExportOptions.Essentials);

        var documents = Assert.Single(pieces);
        Assert.Equal(("documents", "Documents", 0L), (documents.Key, documents.Label, documents.Bytes));
        Assert.Empty(documents.Detail);
        Assert.Equal(0, estimate.Bytes);
        Assert.Equal(["team and members", "skills and lessons", "settings", "backlog", "goals", "open deliverables", "scripts and triggers", "host programs", "team variable names"],
            TeamExportProfile.EssentialsNotCounted);
    }

    [Fact]
    public void TheProfilesJson_HasPiecesAndNotCounted_AfterTheExistingFields()
    {
        var profile = new DataExportProfile("essentials", "Essentials", ["documents"], 12,
            [new EstimatePiece("documents", "Documents", 12, [new EstimateDetail("specs", 9)])], ["settings"]);
        var report = new TeamDataReport(1, DateTimeOffset.UnixEpoch, [], [], [], [profile], [], []);

        var json = TeamRoutes.DataReportJson(report)["profiles"]![0]!.AsObject();

        Assert.Equal(["key", "label", "includes", "estimateBytes", "pieces", "notCounted"], json.Select(p => p.Key));
        var piece = json["pieces"]![0]!.AsObject();
        Assert.Equal(["key", "label", "bytes", "detail"], piece.Select(p => p.Key));
        Assert.Equal(["label", "bytes"], piece["detail"]![0]!.AsObject().Select(p => p.Key));
        Assert.Equal("settings", json["notCounted"]![0]!.GetValue<string>());
    }

    [Fact]
    public void TheLargestList_HoldsAtMostTen()
    {
        var root = Path.Combine(_dir, "team");
        for (var i = 1; i <= 12; i++) Put(Path.Combine(root, "members", "Ada", "home", $"f{i:00}", "x"), i);
        var other = TeamDataDiagnostics.MeasureFolder(root, [], _ => false, Ct).Files.Single(f => f.Kind == "otherHome");
        Assert.Equal(78, other.Bytes);
        Assert.Equal(10, other.Largest.Count);
        Assert.Equal("members/Ada/home/f12", other.Largest[0].Path);
        Assert.Equal(3, other.Largest[^1].Bytes);
    }

    [Fact]
    public void ALink_IsNotFollowed()
    {
        var root = Path.Combine(_dir, "team");
        var outside = Path.Combine(_dir, "outside");
        Put(Path.Combine(outside, "big"), 500);
        Put(Path.Combine(root, "members", "Ada", "home", "own"), 1);
        try { Directory.CreateSymbolicLink(Path.Combine(root, "members", "Ada", "home", "wt-link"), outside); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Assert.Skip("this computer cannot make a link: " + e.Message); }
        var m = TeamDataDiagnostics.MeasureFolder(root, [], _ => false, Ct);
        Assert.Equal(0, m.Files.Single(f => f.Kind == "worktrees").Bytes);
        Assert.Equal(1, Assert.Single(m.Members).HomeBytes);
    }

    [Fact]
    public async Task TheGroups_AreTheEight_AndCountOnlyTheTeamsRows()
    {
        var rig = await NewComputer();
        var alpha = await rig.Engine.CreateTeamAsync("Alpha", ct: Ct);
        var beta = await rig.Engine.CreateTeamAsync("Beta", ct: Ct);
        Card(rig, alpha, "Alpha", "x");
        Card(rig, beta, "Beta", "y");
        Card(rig, beta, "Beta", "z");

        var first = await rig.Engine.DataDiagnosticsAsync(alpha, Ct);
        Assert.Equal(["board", "deliverables", "messages", "runs", "scripts", "hostRuns", "lessons", "settings"], first.Groups.Select(g => g.Key));
        Assert.Equal(["Board", "Deliverables", "Messages", "Runs and transcripts", "Scripts and script runs", "Host runs", "Lessons and retros", "Backlog and settings"],
            first.Groups.Select(g => g.Label));
        var board = first.Groups.Single(g => g.Key == "board");
        Assert.Equal(1, board.Rows);

        // A longer title is that many more bytes; another team's card and a new member count only where they belong.
        using (var c = Db.Open(rig.Db.ConnectionString))
        using (var cmd = c.Command("UPDATE board_cards SET title = $t WHERE team_id = $id;", ("$t", new string('x', 101)), ("$id", alpha))) cmd.ExecuteNonQuery();
        var settingsBefore = first.Groups.Single(g => g.Key == "settings").Rows;
        await rig.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        var second = await rig.Engine.DataDiagnosticsAsync(alpha, Ct);
        Assert.Equal(board.Bytes + 100, second.Groups.Single(g => g.Key == "board").Bytes);
        Assert.True(second.Groups.Single(g => g.Key == "settings").Rows > settingsBefore);
        Assert.Equal(2, (await rig.Engine.DataDiagnosticsAsync(beta, Ct)).Groups.Single(g => g.Key == "board").Rows);
    }

    [Fact]
    public async Task TheBacklogCounts_AreTheItemsAnExportCarries_AndTheLiveOnesOfNoTeam()
    {
        var rig = await NewComputer();
        var alpha = await rig.Engine.CreateTeamAsync("Alpha", ct: Ct);
        await rig.Engine.CreateTeamAsync("Beta", ct: Ct);
        var store = new Yawble.Core.Board.BoardStore(rig.Db.ConnectionString);
        store.AddItem("one", "", "Alpha", "Fix");
        store.AddItem("two", "", "alpha", "Fix");
        store.AddItem("theirs", "", "Beta", "Fix");
        store.AddItem("nobody", "", null, "Fix");
        store.AddItem("gone", "", "Retired", "Fix");
        var archived = store.AddItem("old", "", "Alpha", "Fix");
        var archivedNobody = store.AddItem("old nobody", "", null, "Fix");
        using (var c = Db.Open(rig.Db.ConnectionString))
        using (var cmd = c.Command("UPDATE backlog_items SET archived_at = '2026-12-01T00:00:00Z' WHERE id IN ($a, $b);", ("$a", archived.Id), ("$b", archivedNobody.Id)))
            cmd.ExecuteNonQuery();

        var report = await rig.Engine.DataDiagnosticsAsync(alpha, Ct);

        Assert.Equal(new DataBacklogCounts(Items: 3, Archived: 1, NoTeam: 2), report.Backlog);
        var json = TeamRoutes.DataReportJson(report)["backlog"]!.AsObject();
        Assert.Equal(["items", "archived", "noTeam"], json.Select(p => p.Key));
        Assert.Equal((3L, 1L, 2L), (json["items"]!.GetValue<long>(), json["archived"]!.GetValue<long>(), json["noTeam"]!.GetValue<long>()));
    }

    [Fact]
    public void EveryTeamTable_HasAGroup_AndTheNamedOnesGoWhereTheDesignSays()
    {
        Assert.Equal("board", TeamDataDiagnostics.GroupOf("board_trail"));
        Assert.Equal("deliverables", TeamDataDiagnostics.GroupOf("deliverable_heads"));
        Assert.Equal("messages", TeamDataDiagnostics.GroupOf("messages"));
        Assert.Equal("runs", TeamDataDiagnostics.GroupOf("transcripts"));
        Assert.Equal("runs", TeamDataDiagnostics.GroupOf("run_records"));
        Assert.Equal("scripts", TeamDataDiagnostics.GroupOf("script_runs"));
        Assert.Equal("hostRuns", TeamDataDiagnostics.GroupOf("host_task_runs"));
        Assert.Equal("lessons", TeamDataDiagnostics.GroupOf("skills"));
        Assert.Equal("settings", TeamDataDiagnostics.GroupOf("backlog_items"));
        Assert.Equal("settings", TeamDataDiagnostics.GroupOf("team_settings"));
        var keys = TeamDataDiagnostics.Groups.Select(g => g.Key).ToHashSet();
        Assert.All(TeamDataRegistry.Tables, t => Assert.Contains(TeamDataDiagnostics.GroupOf(t.Name), keys));
    }

    [Fact]
    public async Task TheReport_HasTheMembers_TheRunningFlag_AndTheEssentialsProfile_AsTheRouteAnswersIt()
    {
        var rig = await NewComputer();
        var id = await rig.Engine.CreateTeamAsync("Alpha", ct: Ct);
        await rig.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        await rig.Engine.AddMemberAsync("Alpha", "Bo", ct: Ct);
        var root = TeamRoot(rig, id);
        FillMember(root, "Ada");
        rig.Registry.Add("Alpha/Bo");

        var report = await rig.Engine.DataDiagnosticsAsync(id, Ct);
        var estimate = await rig.Engine.ExportEstimateAsync(id, Ct);

        var ada = report.Members.Single(m => m.Member == "Ada");
        Assert.False(ada.Running);
        Assert.Equal((7L, 13L, 13L, 17L), (ada.CloneBytes, ada.WorktreeBytes, ada.ProfileBytes, ada.TempBytes));
        Assert.True(report.Members.Single(m => m.Member == "Bo").Running);
        var essentials = Assert.Single(report.Profiles);
        Assert.Equal(("essentials", "Essentials", estimate.Bytes), (essentials.Key, essentials.Label, essentials.EstimateBytes));

        var json = TeamRoutes.DataReportJson(report);
        Assert.Equal(id, json["teamId"]!.GetValue<long>());
        Assert.True(DateTimeOffset.TryParse(json["measuredAt"]!.GetValue<string>(), out _));
        Assert.Equal(["key", "label", "rows", "bytes"], json["groups"]![0]!.AsObject().Select(p => p.Key));
        Assert.Equal(["kind", "bytes", "count", "largest"], json["files"]![0]!.AsObject().Select(p => p.Key));
        Assert.Equal(["member", "running", "homeBytes", "cloneBytes", "worktreeBytes", "profileBytes", "tempBytes", "deleted", "folderBytes"], json["members"]![0]!.AsObject().Select(p => p.Key));
        Assert.Equal(["key", "label", "includes", "estimateBytes", "pieces", "notCounted"], json["profiles"]![0]!.AsObject().Select(p => p.Key));
        Assert.Equal(["key", "label", "hasDays", "estimateBytes"], json["parts"]![0]!.AsObject().Select(p => p.Key));
        Assert.Equal(System.Text.Json.JsonValueKind.Array, json["homeFiles"]!.GetValueKind());
        Assert.Equal(System.Text.Json.JsonValueKind.Number, json["members"]![0]!["homeBytes"]!.GetValueKind());
    }

    [Fact]
    public async Task TheCleanUp_IsRefusedForARunningMember_AndRemovesNothing()
    {
        var rig = await NewComputer();
        var id = await rig.Engine.CreateTeamAsync("Alpha", ct: Ct);
        await rig.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        var root = TeamRoot(rig, id);
        FillMember(root, "Ada");
        var home = Path.Combine(root, "members", "Ada", "home");

        rig.Flags.Enter("Alpha", "Ada");
        var launch = await Assert.ThrowsAsync<BusRefusal>(() => rig.Engine.DataCleanupAsync(id, "Ada", ["temp", "profiles", "worktrees"], Ct));
        Assert.Equal("Ada is running; clean up when it is idle.", launch.Message);
        rig.Flags.Exit("Alpha", "Ada");

        rig.Registry.Add("Alpha/Ada");
        var run = await Assert.ThrowsAsync<BusRefusal>(() => rig.Engine.DataCleanupAsync(id, "Ada", ["temp"], Ct));
        Assert.Equal("Ada is running; clean up when it is idle.", run.Message);

        Assert.True(Directory.Exists(Path.Combine(home, "yt", "old")));
        Assert.True(Directory.Exists(Path.Combine(home, "wt1")));
        Assert.True(Directory.Exists(Path.Combine(home, "AppData", "Local", "Packages", "sandbox.abc")));
    }

    [Fact]
    public async Task TheCleanUp_RemovesTheKindsAsked_OfAnIdleMember_AndReportsTheBytes()
    {
        var rig = await NewComputer();
        var id = await rig.Engine.CreateTeamAsync("Alpha", ct: Ct);
        await rig.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        var root = TeamRoot(rig, id);
        FillMember(root, "Ada");
        var home = Path.Combine(root, "members", "Ada", "home");

        var temp = await rig.Engine.DataCleanupAsync(id, "ada", ["temp"], Ct);
        Assert.Equal((17L, 1), (temp.RemovedBytes, temp.RemovedEntries));
        Assert.Empty(temp.Skipped);
        Assert.False(Directory.Exists(Path.Combine(home, "yt", "old")));
        Assert.True(Directory.Exists(Path.Combine(home, "wt1")));

        var rest = await rig.Engine.DataCleanupAsync(id, "Ada", ["profiles", "worktrees"], Ct);
        Assert.Equal((26L, 3), (rest.RemovedBytes, rest.RemovedEntries));
        Assert.False(Directory.Exists(Path.Combine(home, "AppData", "Local", "Packages", "sandbox.abc")));
        Assert.False(Directory.Exists(Path.Combine(home, "wt1")));
        Assert.False(Directory.Exists(Path.Combine(home, "t")));
        // Nothing else is touched.
        Assert.True(File.Exists(Path.Combine(home, ".claude", "settings.json")));
        Assert.True(Directory.Exists(Path.Combine(home, "AppData", "Local", "Packages", "other")));
        Assert.True(Directory.Exists(Path.Combine(home, ".nuget")));
        Assert.True(Directory.Exists(Path.Combine(home, "yt")));

        var json = TeamRoutes.CleanupJson(rest);
        Assert.Equal(["removedBytes", "removedEntries", "skipped"], json.Select(p => p.Key));
    }

    [Fact]
    public async Task TheCleanUp_RefusesAnUnknownKind_AndAnUnknownMember()
    {
        var rig = await NewComputer();
        var id = await rig.Engine.CreateTeamAsync("Alpha", ct: Ct);
        await rig.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        Assert.Equal("bad_kinds", (await Assert.ThrowsAsync<BusRefusal>(() => rig.Engine.DataCleanupAsync(id, "Ada", ["clones"], Ct))).Code);
        Assert.Equal("bad_kinds", (await Assert.ThrowsAsync<BusRefusal>(() => rig.Engine.DataCleanupAsync(id, "Ada", [], Ct))).Code);
        Assert.Equal("no_such_member", (await Assert.ThrowsAsync<BusRefusal>(() => rig.Engine.DataCleanupAsync(id, "Zed", ["temp"], Ct))).Code);
    }

    [Fact]
    public async Task ADeletedMembersFolder_IsMarkedDeleted_WithItsWholeSize_AfterTheCurrentMembers()
    {
        var rig = await NewComputer();
        var id = await rig.Engine.CreateTeamAsync("Alpha", ct: Ct);
        await rig.Engine.AddMemberAsync("Alpha", "Zoe", ct: Ct);
        await rig.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        var root = TeamRoot(rig, id);
        Put(Path.Combine(root, "members", "Zoe", "home", "a"), 5);
        Put(Path.Combine(root, "members", "Aaron", "home", "a"), 30);
        Put(Path.Combine(root, "members", "Aaron", "notes.txt"), 2);
        Put(Path.Combine(root, "members", "Bea", "x"), 3);

        var report = await rig.Engine.DataDiagnosticsAsync(id, Ct);

        var rows = report.Members.Select(m => (m.Member, m.Deleted)).ToList();
        var firstDeleted = rows.FindIndex(r => r.Deleted);
        Assert.Equal(rows.Count - 2, firstDeleted);
        Assert.Contains(("Zoe", false), rows);
        Assert.Contains(("Ada", false), rows);
        Assert.Equal(["Aaron", "Bea"], rows.Skip(firstDeleted).Select(r => r.Member));
        Assert.All(rows.Skip(firstDeleted), r => Assert.True(r.Deleted));
        Assert.Equal(32L, report.Members.Single(m => m.Member == "Aaron").FolderBytes);
        Assert.Equal(5L, report.Members.Single(m => m.Member == "Zoe").FolderBytes);
        var json = TeamRoutes.DataReportJson(report)["members"]!.AsArray();
        Assert.True(json[firstDeleted]!["deleted"]!.GetValue<bool>());
        Assert.Equal(32L, json[firstDeleted]!["folderBytes"]!.GetValue<long>());
        Assert.False(json[0]!["deleted"]!.GetValue<bool>());
    }

    [Fact]
    public async Task RemovingADeletedMembersFolder_RemovesItWhole_AndLeavesTheOthers()
    {
        var rig = await NewComputer();
        var id = await rig.Engine.CreateTeamAsync("Alpha", ct: Ct);
        await rig.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        var root = TeamRoot(rig, id);
        FillMember(root, "Ada");
        Put(Path.Combine(root, "members", "Old", "home", "a"), 30);
        Put(Path.Combine(root, "members", "Old", "repo", "b", "c"), 12);

        var result = await rig.Engine.DataRemoveMemberFolderAsync(id, "Old", Ct);

        Assert.Equal(42L, result.RemovedBytes);
        Assert.Equal(6, result.RemovedEntries);
        Assert.Empty(result.Skipped);
        Assert.False(Directory.Exists(Path.Combine(root, "members", "Old")));
        Assert.True(Directory.Exists(Path.Combine(root, "members", "Ada", "home")));
        Assert.Equal(["removedBytes", "removedEntries", "skipped"], TeamRoutes.CleanupJson(result).Select(p => p.Key));
    }

    [Fact]
    public async Task RemovingAMemberFolder_IsRefused_ForACurrentMember_ARunningName_AMissingFolder_AndNoCleanup()
    {
        var rig = await NewComputer();
        var id = await rig.Engine.CreateTeamAsync("Alpha", ct: Ct);
        await rig.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        var root = TeamRoot(rig, id);
        FillMember(root, "Ada");
        Put(Path.Combine(root, "members", "Old", "a"), 3);

        Assert.Equal("current_member", (await Assert.ThrowsAsync<BusRefusal>(() => rig.Engine.DataRemoveMemberFolderAsync(id, "ada", Ct))).Code);
        Assert.True(Directory.Exists(Path.Combine(root, "members", "Ada", "home")));
        Assert.Equal("no_such_folder", (await Assert.ThrowsAsync<BusRefusal>(() => rig.Engine.DataRemoveMemberFolderAsync(id, "Nobody", Ct))).Code);

        rig.Flags.Enter("Alpha", "Old");
        Assert.Equal("busy", (await Assert.ThrowsAsync<BusRefusal>(() => rig.Engine.DataRemoveMemberFolderAsync(id, "Old", Ct))).Code);
        rig.Flags.Exit("Alpha", "Old");
        rig.Registry.Add("Alpha/Old");
        Assert.Equal("busy", (await Assert.ThrowsAsync<BusRefusal>(() => rig.Engine.DataRemoveMemberFolderAsync(id, "Old", Ct))).Code);
        Assert.True(File.Exists(Path.Combine(root, "members", "Old", "a")));

        rig.Engine.ProfileCleanup = null;
        Assert.Equal("no_cleanup", (await Assert.ThrowsAsync<BusRefusal>(() => rig.Engine.DataRemoveMemberFolderAsync(id, "Old", Ct))).Code);
        Assert.True(File.Exists(Path.Combine(root, "members", "Old", "a")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("a\\b")]
    [InlineData("a/b")]
    [InlineData("..\\Ada")]
    [InlineData("..\\x")]
    [InlineData("../x")]
    [InlineData("C:\\Windows")]
    [InlineData("\\Windows")]
    [InlineData("/etc")]
    public async Task RemovingAMemberFolder_IsRefusedForANameThatIsNotOnePlainFolderName(string name)
    {
        var rig = await NewComputer();
        var id = await rig.Engine.CreateTeamAsync("Alpha", ct: Ct);
        await rig.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        var root = TeamRoot(rig, id);
        FillMember(root, "Ada");
        Put(Path.Combine(root, "x", "keep"), 1);

        var refusal = await Assert.ThrowsAsync<BusRefusal>(() => rig.Engine.DataRemoveMemberFolderAsync(id, name, Ct));

        Assert.Equal("bad_member", refusal.Code);
        Assert.True(File.Exists(Path.Combine(root, "x", "keep")));
        Assert.True(Directory.Exists(Path.Combine(root, "members", "Ada", "home")));
    }

    [Fact]
    public void RemovingAFolder_SkipsAndListsALink_AndALockedEntry_AndKeepsTheFolderThatIsNotEmpty()
    {
        var files = new FakeFiles();
        var folder = @"C:\t\members\Old";
        files.Add(folder, "home");
        files.Add(folder + @"\home", "a", dir: false);
        files.Add(folder + @"\home", "locked", dir: false);
        files.Add(folder, "linked", link: true);
        files.Add(folder + @"\linked", "inside", dir: false);
        files.Add(folder, "b", dir: false);
        files.Locked.Add(folder + @"\home\locked");
        var cleanup = new RunProfileCleanup(files, TimeProvider.System, (_, _) => false, new MemberRunFlags(), null, _ => { });

        var result = cleanup.RemoveFolder("Alpha", "Old", folder)!;

        Assert.Equal(["a", "b"], files.Deleted);
        Assert.Equal((20L, 2), (result.RemovedBytes, result.RemovedEntries));
        Assert.Equal([(folder + @"\home\locked", "locked or in use"), (folder + @"\linked", "a link; links are not followed")],
            result.Skipped.Select(s => (s.Path, s.Reason)));
        Assert.DoesNotContain("inside", files.Deleted);
        Assert.DoesNotContain("home", files.Deleted);
    }

    [Fact]
    public void RemovingAFolder_RemovesTheEmptyFolderItself_AndStopsWhenALaunchStarts()
    {
        var files = new FakeFiles();
        var folder = @"C:\t\members\Old";
        files.Add(folder, "a", dir: false);
        var cleanup = new RunProfileCleanup(files, TimeProvider.System, (_, _) => false, new MemberRunFlags(), null, _ => { });
        var done = cleanup.RemoveFolder("Alpha", "Old", folder)!;
        Assert.Equal(["a", "Old"], files.Deleted);
        Assert.Equal(2, done.RemovedEntries);

        var again = new FakeFiles();
        again.Add(folder, "a", dir: false);
        var going = new RunProfileCleanup(again, TimeProvider.System, (_, _) => true, new MemberRunFlags(), null, _ => { });
        Assert.Null(going.RemoveFolder("Alpha", "Old", folder));
        Assert.Empty(again.Deleted);
    }

    private sealed class FakeFiles : IProfileFiles
    {
        public readonly Dictionary<string, List<ProfileEntry>> Folders = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> Locked = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> Deleted = [];

        public void Add(string folder, string name, bool dir = true, bool link = false)
        {
            if (!Folders.TryGetValue(folder, out var list)) Folders[folder] = list = [];
            list.Add(new ProfileEntry(name, folder + "\\" + name, dir, link, DateTime.UtcNow));
        }

        public IReadOnlyList<ProfileEntry> Children(string folder) => Folders.TryGetValue(folder, out var l) ? [.. l] : [];
        public long Size(ProfileEntry entry) => 10;

        public void Delete(ProfileEntry entry)
        {
            if (Locked.Contains(entry.Path)) throw new IOException("in use");
            Deleted.Add(entry.Name);
            foreach (var list in Folders.Values) list.RemoveAll(e => e.Path == entry.Path);
        }
    }

    [Fact]
    public void ALockedEntry_AndALink_AreSkippedAndListed_TheSignInFoldersAreNeverTouched()
    {
        var files = new FakeFiles();
        var home = @"C:\h";
        files.Add(home + @"\yt", "a");
        files.Add(home + @"\yt", "locked");
        files.Add(home + @"\yt", "linked", link: true);
        files.Add(home, "wt2");
        files.Add(home, ".claude");
        files.Add(home, "t", dir: false);
        files.Locked.Add(home + @"\yt\locked");
        var cleanup = new RunProfileCleanup(files, TimeProvider.System, (_, _) => false, new MemberRunFlags(), null, _ => { });

        var result = cleanup.CleanKinds("Alpha", "Ada", home, ["temp", "worktrees"])!;

        Assert.Equal(["a", "wt2"], files.Deleted);
        Assert.Equal((20L, 2), (result.RemovedBytes, result.RemovedEntries));
        Assert.Equal([(home + @"\yt\locked", "locked or in use"), (home + @"\yt\linked", "a link; links are not followed")],
            result.Skipped.Select(s => (s.Path, s.Reason)));
    }
}
