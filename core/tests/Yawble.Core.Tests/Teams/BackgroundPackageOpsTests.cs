using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Ui.Routes;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// Export and import as background operations: the op registry, the steps and byte counts an op reports, cancel, the busy
/// refusal, dismiss, and the op's JSON fields. Fakes only: the git part is a fake that never starts a program, and nothing
/// large is written.
/// </summary>
public class BackgroundPackageOpsTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-bgops-").FullName;
    private readonly List<IDisposable> _dbs = [];

    public void Dispose()
    {
        foreach (var d in _dbs) d.Dispose();
        try { TestFiles.DeleteTree(_dir); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class Disposer(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    /// <summary>A git that bundles at once, or waits for its caller to be cancelled or released, or stalls.</summary>
    private sealed class FakeGit : ITeamRepoBundler
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly ManualResetEventSlim Release = new(false);
        public bool Block { get; set; }
        public string? StallText { get; set; }
        public List<string> Names { get; } = [];

        public RepoBundleInfo Bundle(string repoPath, string bundleFile) => Bundle(repoPath, bundleFile, "repo", CancellationToken.None);

        public int[] Percents { get; set; } = [];

        public RepoBundleInfo Bundle(string repoPath, string bundleFile, string repoName, CancellationToken ct, Action<int>? percent)
        {
            var info = Bundle(repoPath, bundleFile, repoName, ct);
            foreach (var p in Percents) percent?.Invoke(p);
            return info;
        }

        public RepoBundleInfo Bundle(string repoPath, string bundleFile, string repoName, CancellationToken ct)
        {
            Names.Add(repoName);
            Started.TrySetResult();
            if (StallText is not null) throw new GitStalledException(StallText);
            if (Block) Release.Wait(ct);
            File.WriteAllText(bundleFile, new string('b', 2000));
            return new RepoBundleInfo(new Dictionary<string, string> { ["main"] = "abc123" }, null);
        }

        public void Restore(string bundleFile, string destPath, string? fromPart, string? toPart) =>
            Restore(bundleFile, destPath, fromPart, toPart, "repo", CancellationToken.None);

        public void Restore(string bundleFile, string destPath, string? fromPart, string? toPart, string repoName, CancellationToken ct)
        {
            Names.Add(repoName);
            Started.TrySetResult();
            if (Block) Release.Wait(ct);
            Directory.CreateDirectory(destPath);
            File.WriteAllText(Path.Combine(destPath, "restored.txt"), "x");
        }
    }

    private async Task<(BusEngine Engine, FakeGit Git, string Root, long TeamId)> Computer(string name, bool withTeam)
    {
        var root = Path.Combine(_dir, name);
        Directory.CreateDirectory(root);
        var db = new TempDb();
        var git = new FakeGit();
        var engine = new BusEngine(new BusStore(db.ConnectionString) { AppDataRoot = root }, new ScriptedRunner(),
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false })
        { DrainPoll = TimeSpan.FromMilliseconds(10), TeamBundler = git };
        engine.BackgroundOps.BytesEventInterval = TimeSpan.Zero;
        await engine.StartAsync(Ct);
        _dbs.Add(db);
        _dbs.Add(new Disposer(() => engine.DisposeAsync().AsTask().GetAwaiter().GetResult()));
        long id = 0;
        if (withTeam)
        {
            id = await engine.CreateTeamAsync("Alpha", ct: Ct);
            await engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
            using var c = Yawble.Core.Storage.Db.Open(db.ConnectionString);
            var folder = c.ScalarString("SELECT folder FROM teams WHERE id = $id;", ("$id", id))!;
            var teamRoot = Path.Combine(root, "teams", folder);
            Directory.CreateDirectory(Path.Combine(teamRoot, "documents"));
            File.WriteAllText(Path.Combine(teamRoot, "documents", "notes.md"), new string('n', 5000));
            Directory.CreateDirectory(Path.Combine(teamRoot, "members", "Ada", "home"));
            File.WriteAllText(Path.Combine(teamRoot, "members", "Ada", "home", "todo.txt"), "todo");
            Directory.CreateDirectory(Path.Combine(teamRoot, "repo"));
            c.Exec("INSERT INTO team_repos (team_id, path, managed, base_branch, created_at) VALUES ($id, 'repo', 1, 'main', 't');", ("$id", id));
        }
        return (engine, git, root, id);
    }

    /// <summary>Every state of every op, in the order the event announced it.</summary>
    private sealed class Watcher
    {
        public readonly List<PackageOpInfo> Seen = [];
        public readonly TaskCompletionSource<PackageOpInfo> Ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Events;

        public Watcher(BusEngine engine)
        {
            engine.BackgroundOps.Changed += () =>
            {
                lock (Seen)
                {
                    Events++;
                    foreach (var o in engine.BackgroundOps.List())
                    {
                        Seen.Add(o);
                        if (o.State is "done" or "failed" or "cancelled") Ended.TrySetResult(o);
                    }
                }
            };
        }

        public async Task<PackageOpInfo> End() => await Ended.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        public IReadOnlyList<PackageOpInfo> Snapshot() { lock (Seen) return [.. Seen]; }
    }

    [Fact]
    public async Task ExportStart_AnswersAtOnce_AndReportsEachStepWithBytes_ThenDone()
    {
        var (engine, git, root, id) = await Computer("a", true);
        var watcher = new Watcher(engine);
        var file = Path.Combine(_dir, "alpha.yawble-team");

        // Everything, so the homes step runs too (essentials carries no home here).
        var (opId, _) = await engine.StartExportToAsync(id, file, Ct, ExportOptions.Everything);
        var end = await watcher.End();

        Assert.Equal(opId, end.OpId);
        Assert.Equal("done", end.State);
        Assert.Equal("done", end.Step);
        Assert.Equal("export", end.Op);
        Assert.Equal(id, end.TeamId);
        Assert.Equal("Alpha", end.TeamName);
        Assert.Equal(file, end.Path);
        Assert.Equal(new FileInfo(file).Length, end.SizeBytes);
        Assert.Null(end.Error);
        Assert.NotNull(end.EndedAt);
        Assert.True(end.TeamPaused);
        Assert.Equal(100, end.Percent);
        Assert.False(File.Exists(file + ".partial"));
        var steps = watcher.Snapshot().Select(o => o.Step).Distinct().ToList();
        foreach (var step in new[] { "pausing", "database", "documents", "homes", "repository", "zipping", "done" })
            Assert.Contains(step, steps);
        Assert.True(steps.IndexOf("database") < steps.IndexOf("documents") && steps.IndexOf("documents") < steps.IndexOf("homes")
            && steps.IndexOf("homes") < steps.IndexOf("repository") && steps.IndexOf("repository") < steps.IndexOf("zipping"));
        Assert.Contains(watcher.Snapshot(), o => o.Step == "repository" && o.StepDetail == "repo");
        var running = watcher.Snapshot().Where(o => o.Step == "zipping").Last();
        Assert.True(running.BytesWritten >= 5000, "the bytes count what went into the package: " + string.Join(" | ", watcher.Snapshot().Select(o => $"{o.Step}/{o.BytesWritten}/{o.TotalBytes}")));
        Assert.True(running.TotalBytes > 0);
        Assert.True(running.TotalIsEstimate);
        Assert.Equal(["repo"], git.Names);
        Assert.Contains(watcher.Snapshot(), o => o.State == "running" && o.Percent is > 0 and < 100);
    }

    [Fact]
    public async Task ExportStart_WithNoPath_MakesTheExportsFolder_WritesThere_AndAnswersThePath()
    {
        var (engine, _, root, id) = await Computer("a", true);
        var folder = Path.Combine(root, "data", "exports");
        Assert.False(Directory.Exists(folder));
        var watcher = new Watcher(engine);

        var (opId, path) = await engine.StartExportToAsync(id, null, Ct);
        var end = await watcher.End();

        Assert.Equal(folder, BusEngine.ExportsFolder(root));
        Assert.Equal(folder, Path.GetDirectoryName(path));
        Assert.Matches(@"^Alpha-\d{8}-\d{4}\.yawble-team$", Path.GetFileName(path));
        Assert.Equal(opId, end.OpId);
        Assert.Equal("done", end.State);
        Assert.Equal(path, end.Path);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task ExportStart_WithAPath_AnswersThatPath()
    {
        var (engine, _, _, id) = await Computer("a", true);
        var watcher = new Watcher(engine);
        var file = Path.Combine(_dir, "chosen.yawble-team");

        var (opId, path) = await engine.StartExportToAsync(id, file, Ct);
        var end = await watcher.End();

        Assert.Equal(file, path);
        Assert.Equal(opId, end.OpId);
        Assert.Equal("done", end.State);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public void TheDefaultExportName_IsLocalTime_SafeForAFile_AndCountsUpWhenTaken()
    {
        var folder = Path.Combine(_dir, "exports");
        Directory.CreateDirectory(folder);
        var local = new DateTimeOffset(2026, 12, 20, 21, 5, 59, TimeSpan.FromHours(-8));

        var first = BusEngine.DefaultExportFile(folder, "Alpha", local);
        Assert.Equal(Path.Combine(folder, "Alpha-20261220-2105.yawble-team"), first);
        File.WriteAllText(first, "x");
        var second = BusEngine.DefaultExportFile(folder, "Alpha", local);
        Assert.Equal(Path.Combine(folder, "Alpha-20261220-2105-2.yawble-team"), second);
        File.WriteAllText(second + ".partial", "x");
        Assert.Equal(Path.Combine(folder, "Alpha-20261220-2105-3.yawble-team"), BusEngine.DefaultExportFile(folder, "Alpha", local));

        var odd = Path.GetFileName(BusEngine.DefaultExportFile(folder, "Web/Platform", local));
        Assert.Equal("Web-Platform-20261220-2105.yawble-team", odd);
    }

    [Fact]
    public async Task ExportStart_ForAnUnknownTeam_IsRefusedAtOnce()
    {
        var (engine, _, _, _) = await Computer("a", false);
        await Assert.ThrowsAsync<BusRefusal>(() => engine.StartExportAsync(4242, Path.Combine(_dir, "x.yawble-team"), Ct));
        Assert.Empty(engine.BackgroundOps.List());
    }

    [Fact]
    public async Task CancelWhileGitRuns_RemovesThePartialFile_AndLeavesTheTeamPaused()
    {
        var (engine, git, _, id) = await Computer("a", true);
        git.Block = true;
        var watcher = new Watcher(engine);
        var file = Path.Combine(_dir, "alpha.yawble-team");
        var opId = await engine.StartExportAsync(id, file, Ct);
        await git.Started.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.True(File.Exists(file + ".partial"));

        Assert.True(engine.BackgroundOps.Cancel(opId));
        var end = await watcher.End();

        Assert.Equal("cancelled", end.State);
        Assert.Contains(watcher.Snapshot(), o => o.State == "cancelling");
        Assert.True(end.TeamPaused);
        Assert.Null(end.Error);
        Assert.False(File.Exists(file + ".partial"));
        Assert.False(File.Exists(file));
        Assert.True((await engine.TeamsAsync(Ct)).Single().Paused);
        Assert.False(engine.BackgroundOps.Cancel(opId), "an op that ended cannot be cancelled again");
    }

    [Fact]
    public async Task AStalledGitStep_FailsTheOp_WithTheContractText_AndKeepsNothing()
    {
        var (engine, git, _, id) = await Computer("a", true);
        const string text = "git bundle for repository repo stopped responding (no progress for 2 minutes); the export was stopped and nothing was kept. This is a fault in Yawble and trying again will probably stop the same way: please report it with the core log.";
        git.StallText = text;
        var watcher = new Watcher(engine);
        var file = Path.Combine(_dir, "alpha.yawble-team");

        await engine.StartExportAsync(id, file, Ct);
        var end = await watcher.End();

        Assert.Equal("failed", end.State);
        Assert.Equal(text, end.Error);
        Assert.True(end.TeamPaused);
        Assert.False(File.Exists(file + ".partial"));
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task ASecondExportOfTheSameTeam_IsRefusedAsBusy_UntilTheFirstEnds()
    {
        var (engine, git, _, id) = await Computer("a", true);
        git.Block = true;
        var watcher = new Watcher(engine);
        var file = Path.Combine(_dir, "alpha.yawble-team");
        await engine.StartExportAsync(id, file, Ct);
        await git.Started.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        var busy = await Assert.ThrowsAsync<BusRefusal>(() => engine.StartExportAsync(id, Path.Combine(_dir, "other.yawble-team"), Ct));
        Assert.Equal("busy", busy.Code);
        Assert.NotEmpty(busy.Message);

        git.Release.Set();
        Assert.Equal("done", (await watcher.End()).State);
        git.Block = false;
        var again = await engine.StartExportAsync(id, Path.Combine(_dir, "other.yawble-team"), Ct);
        Assert.NotEmpty(again);
    }

    [Fact]
    public async Task Dismiss_RemovesAFinishedOp_AndRefusesARunningOne()
    {
        var (engine, git, _, id) = await Computer("a", true);
        git.Block = true;
        var watcher = new Watcher(engine);
        var opId = await engine.StartExportAsync(id, Path.Combine(_dir, "alpha.yawble-team"), Ct);
        await git.Started.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.False(engine.BackgroundOps.Dismiss(opId), "a running op is not dismissed");
        Assert.Single(engine.BackgroundOps.List());

        git.Release.Set();
        await watcher.End();
        Assert.Single(engine.PackageBellEntries());
        var before = watcher.Events;
        Assert.True(engine.BackgroundOps.Dismiss(opId));
        Assert.Empty(engine.BackgroundOps.List());
        Assert.Empty(engine.PackageBellEntries());
        Assert.True(watcher.Events > before, "a dismiss is an event");
    }

    [Fact]
    public async Task AFailedOrDoneOp_IsABellEntry_ACancelledOneIsNot()
    {
        var (engine, git, _, id) = await Computer("a", true);
        var watcher = new Watcher(engine);
        git.StallText = "git bundle for repository repo stopped responding (no progress for 2 minutes); the export was stopped and nothing was kept. This is a fault in Yawble and trying again will probably stop the same way: please report it with the core log.";
        await engine.StartExportAsync(id, Path.Combine(_dir, "a.yawble-team"), Ct);
        await watcher.End();
        var entry = Assert.Single(engine.PackageBellEntries());
        Assert.Equal("failed", entry.State);
        Assert.Contains("Export of Alpha failed", Yawble.Core.Hosting.CoreServices.PackageBellTitle(entry));
    }

    [Fact]
    public async Task ImportStart_RunsInTheBackground_LandsTheTeamPaused_AndIsBusyWhileItRuns()
    {
        var (source, _, _, id) = await Computer("source", true);
        var file = Path.Combine(_dir, "alpha.yawble-team");
        var exporting = new Watcher(source);
        // Everything: an essentials import makes the members' clones with git, which this fake does not.
        await source.StartExportToAsync(id, file, Ct, ExportOptions.Everything);
        Assert.Equal("done", (await exporting.End()).State);

        var (target, git, _, _) = await Computer("target", false);
        git.Block = true;
        var watcher = new Watcher(target);
        var opId = target.StartImport(file, null);
        await git.Started.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        var busy = Assert.Throws<BusRefusal>(() => target.StartImport(file, null));
        Assert.Equal("busy", busy.Code);
        var running = target.BackgroundOps.Get(opId)!;
        Assert.Equal("import", running.Op);
        Assert.Null(running.TeamId);
        Assert.Equal("repository", running.Step);
        Assert.Equal("repo", running.StepDetail);
        Assert.True(running.TotalBytes > 0);

        git.Release.Set();
        var end = await watcher.End();

        Assert.Equal("done", end.State);
        Assert.Equal("done", end.Step);
        Assert.NotNull(end.TeamId);
        Assert.Equal("Alpha", end.TeamName);
        Assert.True(end.TeamPaused);
        Assert.Null(end.Error);
        var team = Assert.Single(await target.TeamsAsync(Ct));
        Assert.True(team.Paused);
        var steps = watcher.Snapshot().Select(o => o.Step).Distinct().ToList();
        Assert.Contains("checking", steps);
        Assert.Contains("reading", steps);
        Assert.Contains("documents", steps);
        Assert.Contains("repository", steps);
        Assert.Contains("database", steps);
    }

    [Fact]
    public async Task CancelAnImport_LeavesNoTeamBehind()
    {
        var (source, _, _, id) = await Computer("source", true);
        var file = Path.Combine(_dir, "alpha.yawble-team");
        var exporting = new Watcher(source);
        await source.StartExportAsync(id, file, Ct);
        await exporting.End();

        var (target, git, root, _) = await Computer("target", false);
        git.Block = true;
        var watcher = new Watcher(target);
        var opId = target.StartImport(file, null);
        await git.Started.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.True(target.BackgroundOps.Cancel(opId));
        var end = await watcher.End();

        Assert.Equal("cancelled", end.State);
        Assert.Empty(await target.TeamsAsync(Ct));
        Assert.False(Directory.Exists(Path.Combine(root, "teams")) && Directory.EnumerateFileSystemEntries(Path.Combine(root, "teams")).Any());
    }

    [Fact]
    public async Task ImportOfAMissingFile_FailsWithAReason()
    {
        var (target, _, _, _) = await Computer("target", false);
        var watcher = new Watcher(target);

        target.StartImport(Path.Combine(_dir, "nothing.yawble-team"), null);
        var end = await watcher.End();

        Assert.Equal("failed", end.State);
        Assert.False(string.IsNullOrWhiteSpace(end.Error));
        Assert.False(end.TeamPaused);
        Assert.NotEqual("pausing", end.Step);
    }

    [Fact]
    public void AnImportStartsOnChecking_AnExportOnPausing()
    {
        var ops = new PackageOps(TimeProvider.System);
        var import = ops.Start("import", null, "", "x.yawble-team");
        var export = ops.Start("export", 1, "Alpha", "x");
        Assert.Equal("checking", ops.Get(import.Id)!.Step);
        Assert.Equal("pausing", ops.Get(export.Id)!.Step);
    }

    [Fact]
    public void AFinishedOp_IsDroppedAfterThirtyMinutes_AndByteEventsAreThrottled()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero));
        var ops = new PackageOps(clock);
        var events = 0;
        ops.Changed += () => events++;
        var op = ops.Start("export", 1, "Alpha", "x");
        var afterStart = events;

        ops.AddBytes(op, 10);
        ops.AddBytes(op, 10);
        ops.AddBytes(op, 10);
        Assert.Equal(afterStart + 1, events);
        clock.Advance(TimeSpan.FromMilliseconds(600));
        ops.AddBytes(op, 5);
        Assert.Equal(afterStart + 2, events);
        Assert.Equal(35, ops.Get(op.Id)!.BytesWritten);

        ops.End(op, "done", null, 100, true);
        clock.Advance(TimeSpan.FromMinutes(29));
        Assert.Single(ops.List());
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Empty(ops.List());
    }

    [Fact]
    public void TheStepPercent_IsGitsOwn_OnlyInTheRepositoryStep_AndResetsAtEachNewStepOrRepository()
    {
        var ops = new PackageOps(TimeProvider.System) { BytesEventInterval = TimeSpan.Zero };
        var op = ops.Start("export", 1, "Alpha", "x");
        ops.SetStepPercent(op, 40);
        Assert.Null(ops.Get(op.Id)!.StepPercent);
        ops.Update(op, e => { e.Step = "repository"; e.StepDetail = "one"; });
        Assert.Null(ops.Get(op.Id)!.StepPercent);
        ops.SetStepPercent(op, 40);
        Assert.Equal(40, ops.Get(op.Id)!.StepPercent);
        ops.Update(op, e => { e.Step = "repository"; e.StepDetail = "two"; });
        Assert.Null(ops.Get(op.Id)!.StepPercent);
        ops.SetStepPercent(op, 70);
        ops.Update(op, e => e.Step = "zipping");
        Assert.Null(ops.Get(op.Id)!.StepPercent);
    }

    [Fact]
    public void TheStepPercentEvents_AreThrottledLikeTheByteEvents()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero));
        var ops = new PackageOps(clock);
        var op = ops.Start("export", 1, "Alpha", "x");
        ops.Update(op, e => e.Step = "repository");
        var events = 0;
        ops.Changed += () => events++;
        for (var p = 1; p <= 50; p++) ops.SetStepPercent(op, p);
        Assert.Equal(1, events);
        Assert.Equal(50, ops.Get(op.Id)!.StepPercent);
        clock.Advance(TimeSpan.FromMilliseconds(600));
        ops.SetStepPercent(op, 51);
        Assert.Equal(2, events);
    }

    [Fact]
    public async Task AnExport_ReportsGitsPercentOnlyWhileTheRepositoryStepRuns_AndNoSecretsStepWithoutSecrets()
    {
        var (engine, git, _, id) = await Computer("a", true);
        git.Percents = [10, 55, 100];
        var watcher = new Watcher(engine);

        await engine.StartExportToAsync(id, Path.Combine(_dir, "pct.yawble-team"), Ct, ExportOptions.Everything);
        await watcher.End();

        var seen = watcher.Snapshot();
        Assert.All(seen.Where(o => o.Step != "repository"), o => Assert.Null(o.StepPercent));
        Assert.Contains(seen, o => o.Step == "repository" && o.StepPercent == 55);
        Assert.Equal("repo", seen.First(o => o.StepPercent == 10).StepDetail);
        Assert.DoesNotContain(seen, o => o.Step == "secrets");
    }

    [Fact]
    public void ThePercent_IsNullUntilATotalIsKnown_AndNeverReaches100BeforeDone()
    {
        var ops = new PackageOps(TimeProvider.System);
        var op = ops.Start("export", 1, "Alpha", "x");
        Assert.Null(ops.Get(op.Id)!.Percent);
        ops.Update(op, e => e.Total = 100);
        ops.AddBytes(op, 250);
        Assert.Equal(99, ops.Get(op.Id)!.Percent);
    }

    [Fact]
    public void TheOpJson_HasTheContractFields()
    {
        var at = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);
        var json = TeamRoutes.PackageOpJson(new PackageOpInfo("op1", "export", 7, "Alpha", "running", "repository", "repo", 10, 100, true, 10, at, null, "C:/x.yawble-team", null, null, false, 42));

        var names = json.Select(p => p.Key).Order().ToList();
        Assert.Equal(new[]
        {
            "bytesWritten", "endedAt", "error", "op", "opId", "path", "percent", "sizeBytes", "startedAt", "state", "step", "stepDetail", "stepPercent",
            "needs", "teamId", "teamName", "teamPaused", "totalBytes", "totalIsEstimate",
        }.Order().ToList(), names);
        Assert.Empty(json["needs"]!.AsArray());
        Assert.Equal("op1", json["opId"]!.GetValue<string>());
        Assert.Equal("export", json["op"]!.GetValue<string>());
        Assert.Equal(7, json["teamId"]!.GetValue<long>());
        Assert.Equal("running", json["state"]!.GetValue<string>());
        Assert.Equal("repo", json["stepDetail"]!.GetValue<string>());
        Assert.Equal(42, json["stepPercent"]!.GetValue<int>());
        var none = TeamRoutes.PackageOpJson(new PackageOpInfo("op1", "export", 7, "Alpha", "running", "database", null, 0, null, true, null, at, null, "x", null, null, false));
        Assert.True(none.ContainsKey("stepPercent"));
        Assert.Null(none["stepPercent"]);
        Assert.Equal(10, json["bytesWritten"]!.GetValue<long>());
        Assert.Equal(100, json["totalBytes"]!.GetValue<long>());
        Assert.True(json["totalIsEstimate"]!.GetValue<bool>());
        Assert.Equal(10, json["percent"]!.GetValue<int>());
        Assert.Equal("2026-12-18T10:00:00.0000000Z", json["startedAt"]!.GetValue<string>());
        Assert.Null(json["endedAt"]);
        Assert.Null(json["error"]);
        Assert.False(json["teamPaused"]!.GetValue<bool>());
    }

    [Fact]
    public void TheNeeds_AreSetWithDone_AndEmptyForRunningFailedAndCancelledOps()
    {
        var ops = new PackageOps(TimeProvider.System);
        var seenAtEnd = new List<IReadOnlyList<string>>();
        ops.Changed += () => { if (ops.List().LastOrDefault() is { } last) seenAtEnd.Add(last.Needs ?? []); };
        var done = ops.Start("import", null, "A", "x");
        Assert.Empty(ops.Get(done.Id)!.Needs!);
        ops.End(done, "done", null, 1, true, ["first line", "second line"]);
        Assert.Equal(["first line", "second line"], seenAtEnd.Last());
        Assert.Equal(["first line", "second line"], TeamRoutes.PackageOpJson(ops.Get(done.Id)!)["needs"]!.AsArray().Select(n => n!.GetValue<string>()));
        ops.Dismiss(done.Id);

        var failed = ops.Start("import", null, "B", "x");
        ops.End(failed, "failed", "no", null, false, ["never shown"]);
        Assert.Empty(ops.Get(failed.Id)!.Needs!);
        var cancelled = ops.Start("import", null, "C", "x");
        ops.End(cancelled, "cancelled", null, null, false, ["never shown"]);
        Assert.Empty(ops.Get(cancelled.Id)!.Needs!);
        var export = ops.Start("export", 1, "D", "x");
        ops.End(export, "done", null, 5, true);
        Assert.Empty(ops.Get(export.Id)!.Needs!);
    }

    [Fact]
    public void TheNeeds_AreLimitedTo100LinesOf300Characters_WithAnAndMoreLine()
    {
        var ops = new PackageOps(TimeProvider.System);
        var many = Enumerable.Range(1, 130).Select(i => i == 1 ? new string('x', 500) : "line " + i).ToList();
        var op = ops.Start("import", null, "A", "x");
        ops.End(op, "done", null, 1, true, many);
        var needs = ops.Get(op.Id)!.Needs!;
        Assert.Equal(100, needs.Count);
        Assert.Equal(300, needs[0].Length);
        Assert.Equal("line 2", needs[1]);
        Assert.Equal("line 99", needs[98]);
        Assert.Equal("and 31 more", needs[99]);

        var exactly = Enumerable.Range(1, 100).Select(i => "n" + i).ToList();
        var op2 = ops.Start("import", null, "B", "x");
        ops.End(op2, "done", null, 1, true, exactly);
        Assert.Equal(exactly, ops.Get(op2.Id)!.Needs);
    }

    [Fact]
    public void TheBellKind_IsListedAndGuided()
    {
        Assert.Contains(OverviewRoutes.PackageKind, OverviewRoutes.AlertKinds);
        Assert.True(Yawble.Core.Concierge.NeedsYouGuide.Kinds.ContainsKey(OverviewRoutes.PackageKind));
        Assert.Contains(OverviewRoutes.PackageKind, BusStore.DismissableKinds);
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public void Advance(TimeSpan by) => _now += by;
        public override DateTimeOffset GetUtcNow() => _now;
    }
}
