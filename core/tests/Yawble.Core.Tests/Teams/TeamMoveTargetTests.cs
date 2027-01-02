using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Link;
using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Policy;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>The target side of a cloud team move: download sealed parts, import with stage 3's import, report, and leave nothing behind on a failure or a cancel. Fakes only.</summary>
public class TeamMoveTargetTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string MoveId = "move0123456789abcdef0123456789ab";

    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-movein-").FullName;
    private readonly List<IDisposable> _dbs = [];
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _log = new();

    public void Dispose()
    {
        foreach (var d in _dbs) d.Dispose();
        try { TestFiles.DeleteTree(_dir); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class Disposer(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    private sealed class FakeBundler : ITeamRepoBundler
    {
        public RepoBundleInfo Bundle(string repoPath, string bundleFile) => throw new NotSupportedException();
        public void Restore(string bundleFile, string destPath, string? fromPart, string? toPart) => throw new NotSupportedException();
    }

    private sealed class FakeCloud : ITeamMoveTargetCloud
    {
        public Dictionary<int, byte[]> Parts { get; } = [];
        public List<(string State, long Done, long Total, string? Note)> Progresses { get; } = [];
        public List<MoveReady> Readies { get; } = [];
        public int GetFailures { get; set; }
        public int GetTimeouts { get; set; }
        public TaskCompletionSource? GetGate { get; set; }
        public TaskCompletionSource GetReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<byte[]> GetPartAsync(string moveId, int n, CancellationToken ct)
        {
            GetReached.TrySetResult();
            if (GetGate is { } gate) await gate.Task.WaitAsync(ct);
            if (GetFailures > 0) { GetFailures--; throw new HttpRequestException("network"); }
            // The HTTP client's timeout: a cancel exception that nobody asked for.
            if (GetTimeouts > 0) { GetTimeouts--; throw new TaskCanceledException("timed out", new TimeoutException()); }
            return Parts[n];
        }

        public Action<string, long>? OnProgress { get; set; }

        public void Progress(string moveId, string state, long done, long total, string? note)
        {
            Progresses.Add((state, done, total, note));
            OnProgress?.Invoke(state, done);
        }

        public void Ready(MoveReady ready) => Readies.Add(ready);
        public void PairAnswered(string moveId, bool confirmed) { }
    }

    private async Task<(BusEngine Engine, string Root, string Db)> NewEngine(string name)
    {
        var root = Path.Combine(_dir, name);
        Directory.CreateDirectory(root);
        var db = new TempDb(pooled: true);
        var engine = new BusEngine(new BusStore(db.ConnectionString) { AppDataRoot = root }, new ScriptedRunner(),
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false, Log = _log.Enqueue })
        { DrainPoll = TimeSpan.FromMilliseconds(10), TeamBundler = new FakeBundler() };
        await engine.StartAsync(Ct);
        _dbs.Add(db);
        _dbs.Add(new Disposer(() => engine.DisposeAsync().AsTask().GetAwaiter().GetResult()));
        return (engine, root, db.ConnectionString);
    }

    private sealed record Setup(BusEngine Target, FakeCloud Cloud, TeamMoveTarget Move, string StateDir, string PackageFile, byte[] Key, string Hash, string Uid, int Parts)
    {
        /// <summary>The source computer, holding team Alpha.</summary>
        public BusEngine Source { get; init; } = null!;

        /// <summary>The target computer's database.</summary>
        public string TargetDb { get; init; } = "";
    }

    /// <summary>A source computer's team "Alpha", exported and sealed as the cloud would hold it; and a target computer.</summary>
    private async Task<Setup> NewTarget(int extraMegabytes = 0, Action<string, long>? seedSource = null, Action<string>? seedTarget = null,
        Func<BusEngine, string, Task>? useSource = null, ExportOptions? options = null)
    {
        var (source, sroot, sdb) = await NewEngine("source");
        var id = await source.CreateTeamAsync("Alpha", ct: Ct);
        await source.AddMemberAsync("Alpha", "Ada", ct: Ct);
        using var c = Db.Open(sdb);
        var uid = TeamKeys.UidOf((byte[])c.Scalar("SELECT uid FROM teams WHERE id = $id;", ("$id", id))!).ToString("D");
        var folder = c.ScalarString("SELECT folder FROM teams WHERE id = $id;", ("$id", id))!;
        var teamRoot = Path.Combine(sroot, "teams", folder);
        Directory.CreateDirectory(Path.Combine(teamRoot, "documents"));
        File.WriteAllText(Path.Combine(teamRoot, "documents", "notes.md"), "# notes");
        if (extraMegabytes > 0)
        {
            var big = new byte[extraMegabytes * 1024 * 1024];
            RandomNumberGenerator.Fill(big);
            File.WriteAllBytes(Path.Combine(teamRoot, "documents", "big.bin"), big);
        }
        seedSource?.Invoke(sdb, id);
        var file = Path.Combine(_dir, "package.zip");
        if (useSource is not null) await useSource(source, sdb);
        await source.ExportTeamAsync(id, file, Ct, options);

        var plain = new FileInfo(file).Length;
        var parts = TeamMoveParts.PartCount(plain);
        var key = TeamMoveParts.NewKey();
        var cloud = new FakeCloud();
        var bytes = await File.ReadAllBytesAsync(file, Ct);
        for (var n = 1; n <= parts; n++)
            cloud.Parts[n] = TeamMoveParts.Seal(key, MoveId, n, parts, bytes.AsSpan((n - 1) * TeamMoveParts.PartSize, TeamMoveParts.StoredSize(plain, n) - TeamMoveParts.Overhead));
        var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

        var (target, _, tdb) = await NewEngine("target");
        seedTarget?.Invoke(tdb);
        var stateDir = Path.Combine(_dir, "target", "data", "moves-in");
        var move = new TeamMoveTarget(target, cloud, stateDir) { ProgressInterval = TimeSpan.Zero };
        return new Setup(target, cloud, move, stateDir, file, key, hash, uid, parts) { Source = source, TargetDb = tdb };
    }

    private static Task<bool> Start(Setup s, bool goAheadAnyway = false, string? name = null) =>
        s.Move.ImportAsync(MoveId, Convert.ToBase64String(s.Key), s.Cloud.Parts.Values.Sum(p => (long)p.Length), s.Parts, s.Hash, goAheadAnyway: goAheadAnyway, name: name);

    /// <summary>The agent CLIs team Alpha's members use: what the target's fake computer lacks until a test installs them.</summary>
    private static List<string> ClisOf(Setup s) =>
        [.. TeamPackageImport.NeedsOfFile(s.PackageFile).Needs.Agents.Select(a => a.Cli).Distinct(StringComparer.OrdinalIgnoreCase)];

    [Fact]
    public async Task Preview_TheTargetChecksTheSourcesNeeds_BeforeTheSourcePausesAnything()
    {
        var s = await NewTarget();
        var probe = new FakeDependencyProbe();
        s.Target.DependencyProbe = probe;
        // The export that made the parts left the source's team paused; the person resumed it before moving.
        await s.Source.ResumeTeamAsync("Alpha", Ct);
        var sourceMove =new TeamMoveSource(s.Source, new NoSourceCloud(), Path.Combine(_dir, "src-state"));
        var sourceLink = new TeamMoveLink(sourceMove, () => true);
        var targetLink = new TeamMoveLink(new TeamMoveSource(s.Target, new NoSourceCloud(), Path.Combine(_dir, "tgt-src-state")), () => true, null, s.Move);

        // The cloud asks the source first, then relays its needs and repoNames to the target.
        var asSource = await sourceLink.HandleAsync(new JsonObject { ["type"] = "teams.movePreview", ["id"] = "1", ["teamUid"] = s.Uid, ["role"] = "source" }, Ct);
        Assert.True(asSource["ok"]!.GetValue<bool>());
        Assert.IsType<JsonObject>(asSource["needs"]);
        Assert.IsType<JsonArray>(asSource["repoNames"]);
        var asTarget = await targetLink.HandleAsync(new JsonObject
        {
            ["type"] = "teams.movePreview", ["id"] = "2", ["moveId"] = MoveId, ["teamUid"] = s.Uid, ["role"] = "target",
            ["needs"] = asSource["needs"]!.DeepClone(), ["repoNames"] = asSource["repoNames"]!.DeepClone(),
        }, Ct);
        Assert.True(asTarget["ok"]!.GetValue<bool>());
        var dependencies = asTarget["dependencies"]!.AsObject();
        Assert.False(dependencies["ready"]!.GetValue<bool>());
        Assert.Equal(ClisOf(s).Order(StringComparer.OrdinalIgnoreCase),
            dependencies["missing"]!.AsArray().Select(m => m!["name"]!.GetValue<string>()).Order(StringComparer.OrdinalIgnoreCase));
        Assert.Contains(probe.Asked, a => a.StartsWith("cli:", StringComparison.Ordinal));

        // Nothing on the source moved: the team is not paused and no move is open there.
        Assert.False(Assert.Single(await s.Source.TeamsAsync(Ct)).Paused);
        Assert.Empty(sourceMove.OpenMoveIds());

        // Check again: the preview asked again sees what was installed since.
        foreach (var cli in ClisOf(s)) { probe.InstalledClis.Add(cli); probe.SignedInClis.Add(cli); }
        var again = await s.Move.PreviewAsync(s.Uid, null, Ct, MoveId, needs: TeamNeeds.Parse(asSource["needs"]!.ToJsonString()), repoNames: ["main"]);
        Assert.True(again["dependencies"]!["ready"]!.GetValue<bool>());

        // A cloud that relays no needs gets no check.
        Assert.Null((await s.Move.PreviewAsync(s.Uid, null, Ct, MoveId))["dependencies"]);
    }

    [Fact]
    public async Task Import_OfAMove_KeepsDismissedCardAndStalledAlertsDismissed()
    {
        string targetDb = "";
        var s = await NewTarget(options: ExportOptions.Everything, seedTarget: db => targetDb = db, useSource: async (source, db) =>
        {
            await source.AddMemberAsync("Alpha", DismissedAlerts.Tester, ct: Ct);
            await source.DrainTeamAsync("Alpha", Ct);
            await DismissedAlerts.LeftOut(source, db, "Alpha");
            DismissedAlerts.Stalled(db, "Alpha");
            await DismissedAlerts.ShowStalls(source, db, "Alpha");
            var alerts = await DismissedAlerts.Shown(source, db);
            Assert.Equal(["card", "stalled"], alerts.Select(a => a.Kind).Order());
            foreach (var a in alerts) await DismissedAlerts.Dismiss(source, db, a);
        });
        s.Target.DependencyProbe = new FakeDependencyProbe();

        await Start(s, goAheadAnyway: true);
        await s.Move.WaitAsync(MoveId);
        Assert.Equal("staged", s.Move.StateOf(MoveId));
        await DismissedAlerts.ShowStalls(s.Target, targetDb, "Alpha");

        Assert.Empty(await DismissedAlerts.Shown(s.Target, targetDb));
        using (var c = Db.Open(targetDb)) c.Exec("DELETE FROM app_meta WHERE key = 'ui.alertsDismissed';");
        Assert.Equal(["card", "stalled"], (await DismissedAlerts.Shown(s.Target, targetDb)).Select(a => a.Kind).Order());
    }

    [Fact]
    public async Task AMoveReadyTheLinkMayHaveLost_IsToldAgainAtTheNextConnect_WhileTheCloudKnowsTheMove()
    {
        var s = await NewTarget();
        s.Target.DependencyProbe = new FakeDependencyProbe();
        await Start(s, goAheadAnyway: true);
        await s.Move.WaitAsync(MoveId);
        Assert.Equal("staged", s.Move.StateOf(MoveId));
        var first = Assert.Single(s.Cloud.Readies);
        Assert.True(first.Ok);

        // The link came back and the cloud still knows the move: its ready goes again, each connect, until the team is active.
        Assert.Empty(await s.Move.RecoverAsync(_ => Task.FromResult(true), Ct));
        Assert.Equal([first, first], s.Cloud.Readies);
        await s.Move.RecoverAsync(_ => Task.FromResult(true), Ct);
        Assert.Equal(3, s.Cloud.Readies.Count);

        s.Move.Activate(MoveId);
        await s.Move.RecoverAsync(_ => Task.FromResult(true), Ct);
        Assert.Equal(3, s.Cloud.Readies.Count);
    }

    [Fact]
    public async Task AFailedMovesReady_IsToldAgainOnce_AndAStagedOneTheCloudForgotIsNot()
    {
        var failed = await NewTarget();
        failed.Target.DependencyProbe = new FakeDependencyProbe();
        await Start(failed);
        await failed.Move.WaitAsync(MoveId);
        Assert.False(Assert.Single(failed.Cloud.Readies).Ok);
        await failed.Move.RecoverAsync(_ => Task.FromResult(true), Ct);
        Assert.Equal(2, failed.Cloud.Readies.Count);
        await failed.Move.RecoverAsync(_ => Task.FromResult(true), Ct);
        Assert.Equal(2, failed.Cloud.Readies.Count);
    }

    [Fact]
    public async Task AStagedMovesReady_IsNotToldAgain_WhenTheCloudForgotTheMove()
    {
        var gone = await NewTarget();
        gone.Target.DependencyProbe = new FakeDependencyProbe();
        await Start(gone, goAheadAnyway: true);
        await gone.Move.WaitAsync(MoveId);
        Assert.Single(gone.Cloud.Readies);
        await gone.Move.RecoverAsync(_ => Task.FromResult(false), Ct);
        Assert.Single(gone.Cloud.Readies);
    }

    [Fact]
    public async Task APartFetch_ThatTimesOut_IsNotACancel_ItIsRepeated()
    {
        var s = await NewTarget();
        s.Target.DependencyProbe = new FakeDependencyProbe();
        s.Cloud.GetTimeouts = 2;
        await Start(s, goAheadAnyway: true);
        await s.Move.WaitAsync(MoveId);
        Assert.Equal("staged", s.Move.StateOf(MoveId));
        Assert.True(Assert.Single(s.Cloud.Readies).Ok);
    }

    [Fact]
    public async Task APartFetch_ThatKeepsTimingOut_FailsTheMove_AndIsToldNotSilentlyDropped()
    {
        var s = await NewTarget();
        s.Target.DependencyProbe = new FakeDependencyProbe();
        s.Cloud.GetTimeouts = 100;
        await Start(s, goAheadAnyway: true);
        await s.Move.WaitAsync(MoveId);
        Assert.Equal("failed", s.Move.StateOf(MoveId));
        Assert.False(Assert.Single(s.Cloud.Readies).Ok);
        Assert.Empty(await s.Target.TeamsAsync(Ct));
    }

    [Fact]
    public async Task Import_WhileSomethingIsMissing_FailsTheMoveBeforeImporting()
    {
        var s = await NewTarget();
        s.Target.DependencyProbe = new FakeDependencyProbe();

        await Start(s);
        await s.Move.WaitAsync(MoveId);
        var refused = Assert.Single(s.Cloud.Readies);
        Assert.False(refused.Ok);
        Assert.Equal([TeamDependencyCheck.MissingCode], refused.Failed);
        Assert.Equal("failed", s.Move.StateOf(MoveId));
        Assert.Empty(await s.Target.TeamsAsync(Ct));
        Assert.Empty(Directory.GetFiles(s.StateDir, "*.package"));
    }

    [Fact]
    public async Task Import_WithGoAheadAnyway_ImportsWhatIsMissingToo_AndWritesTheChecklist()
    {
        var s = await NewTarget();
        var probe = new FakeDependencyProbe();
        s.Target.DependencyProbe = probe;

        var link = new TeamMoveLink(new TeamMoveSource(s.Target, new NoSourceCloud(), Path.Combine(_dir, "src-state")), () => true, null, s.Move);
        var accepted = await link.HandleAsync(new JsonObject
        {
            ["type"] = "teams.moveImport", ["id"] = "1", ["moveId"] = MoveId, ["contentKey"] = Convert.ToBase64String(s.Key),
            ["bytes"] = 1000L, ["parts"] = s.Parts, ["manifestHash"] = s.Hash, ["goAheadAnyway"] = true,
        }, Ct);
        Assert.True(accepted["accepted"]!.GetValue<bool>());
        await s.Move.WaitAsync(MoveId);
        Assert.Equal("staged", s.Move.StateOf(MoveId));
        Assert.True(Assert.Single(s.Cloud.Readies).Ok);

        // The moved team's checklist lists the CLIs this computer lacks, and an item clears once the probe finds it.
        var team = Assert.Single(await s.Target.TeamsAsync(Ct));
        var items = await s.Target.ReadyChecklistAsync(team.Id, Ct);
        Assert.Equal(ClisOf(s).Order(StringComparer.OrdinalIgnoreCase), items.Select(i => i.Name).Order(StringComparer.OrdinalIgnoreCase));
        Assert.All(items, i => Assert.Equal(TeamReadyChecklist.CliMissing, i.Kind));
        foreach (var cli in ClisOf(s)) probe.InstalledClis.Add(cli);
        Assert.Empty(await s.Target.ReadyChecklistAsync(team.Id, Ct));
    }

    [Fact]
    public async Task Import_OfAMove_ListsEachEntryThatIsNotReadyAsLater_LeavesTheBindingsOpen_AndAddsNoRule()
    {
        var binding = "{\"name\":\"GH\",\"connectionId\":\"1\",\"field\":\"token\",\"connectionName\":\"Release keys\"}";
        var s = await NewTarget(seedSource: (db, team) =>
        {
            using var c = Db.Open(db);
            c.Exec("INSERT INTO connections (name, store_key, kind, fields, created_at, updated_at) VALUES ('Release keys', 'k-1', 'secret', '[]', 't', 't');");
            c.Exec("INSERT INTO host_tasks (team_id, name, repo, program, args, workdir, timeout_s, env_names, watch, pin_mode, created_at, updated_at, env_from_connections) "
                + $"VALUES ({team}, 'build', '', 'tool', '[]', '', 60, '[]', '[]', 'files', 't', 't', '[{binding}]');");
            c.Exec("INSERT INTO integrations (kind, name, enabled_all, created_at, updated_at) VALUES ('cli', 'gh', 0, 't', 't');");
            c.Exec($"INSERT INTO integration_teams (integration_id, team_id) SELECT id, {team} FROM integrations;");
            c.Exec($"INSERT INTO integration_rules (integration_id, team_id, pattern, decision, created_at) SELECT id, {team}, 'pr view *', 'allow', 't' FROM integrations;");
            c.Exec("INSERT INTO mcp_servers (name, command, enabled_all, created_at, updated_at) VALUES ('docs', 'x', 0, 't', 't');");
            c.Exec($"INSERT INTO mcp_server_teams (server_id, team_id) SELECT id, {team} FROM mcp_servers;");
        }, seedTarget: db =>
        {
            using var c = Db.Open(db);
            c.Exec("INSERT INTO integrations (kind, name, enabled_all, created_at, updated_at) VALUES ('cli', 'gh', 0, 't', 't');"); // the same name, offered to no team
        });
        var probe = new FakeDependencyProbe();
        s.Target.DependencyProbe = probe;

        await Start(s, goAheadAnyway: true);
        await s.Move.WaitAsync(MoveId);

        var team = Assert.Single(await s.Target.TeamsAsync(Ct));
        probe.Connections.Add((team.Id, "Release keys")); // the box does not list the Connection as not working
        var items = (await s.Target.ReadyChecklistAsync(team.Id, Ct)).Where(i => i.Kind == TeamReadyChecklist.NotLinked).ToList();
        // one item for each entry left for later (the Connection a program reads, the CLI, and the MCP server nothing here fits); none from the comparison
        // a copy gets (a move is not a copy)
        Assert.All(items, i => Assert.NotNull(i.Link));
        Assert.Equal(["Release keys", "docs", "gh"], items.Select(i => i.Name).Order(StringComparer.Ordinal));
        Assert.Equal(items.Count, items.Select(i => i.Link!["key"]!.GetValue<string>()).Distinct().Count());
        using var c = Db.Open(s.TargetDb);
        Assert.Equal(0, c.ScalarLong("SELECT count(*) FROM integration_rules;"));
        Assert.Equal(0, c.ScalarLong("SELECT count(*) FROM integration_teams;"));
        Assert.Contains("\"connectionId\":\"\"", c.ScalarString("SELECT env_from_connections FROM host_tasks WHERE name = 'build';"));
    }

    [Fact]
    public async Task Import_WhenNothingIsMissing_GoesAheadWithoutTheFlag()
    {
        var s = await NewTarget();
        var probe = new FakeDependencyProbe();
        foreach (var cli in ClisOf(s)) { probe.InstalledClis.Add(cli); probe.SignedInClis.Add(cli); }
        s.Target.DependencyProbe = probe;

        await Start(s);
        await s.Move.WaitAsync(MoveId);
        Assert.True(Assert.Single(s.Cloud.Readies).Ok);
        Assert.Equal("staged", s.Move.StateOf(MoveId));
        Assert.Empty(s.Target.ReadyChecklist.Stored(Assert.Single(await s.Target.TeamsAsync(Ct)).Id));
    }

    [Fact]
    public async Task Import_DownloadsOpensAndImports_TheTeamLandsPaused_AndTheCloudIsToldReady()
    {
        var s = await NewTarget();
        Assert.True(await Start(s));
        await s.Move.WaitAsync(MoveId);

        Assert.Equal("staged", s.Move.StateOf(MoveId));
        var teams = await s.Target.TeamsAsync(Ct);
        var team = Assert.Single(teams);
        Assert.Equal("Alpha", team.Name);
        Assert.True(team.Paused);
        var ready = Assert.Single(s.Cloud.Readies);
        Assert.True(ready.Ok);
        Assert.Empty(ready.Failed);
        Assert.Equal(["downloading", "importing", "verifying"], s.Cloud.Progresses.Select(p => p.State).Distinct().ToList());
        Assert.Contains(s.Cloud.Progresses, p => p.State == "downloading" && p.Done == p.Total);
        Assert.Empty(Directory.GetFiles(s.StateDir, "*.package"));
        Assert.Equal([MoveId], s.Move.OpenMoveIds());
        Assert.DoesNotContain(Convert.ToBase64String(s.Key), File.ReadAllText(Path.Combine(s.StateDir, "in-" + MoveId + ".json")));
    }

    [Fact]
    public async Task Import_OfSeveralParts_FetchesEachInOrder_AndARepeatWhileStagedStartsNothing()
    {
        var s = await NewTarget(extraMegabytes: 9);
        Assert.True(s.Parts > 1);
        await Start(s);
        await s.Move.WaitAsync(MoveId);
        Assert.Equal("staged", s.Move.StateOf(MoveId));
        Assert.True(await Start(s));
        await s.Move.WaitAsync(MoveId);
        Assert.Single(s.Cloud.Readies);
        Assert.Single(await s.Target.TeamsAsync(Ct));
    }

    [Fact]
    public async Task Import_ATakenName_WithNoNameSent_GetsTheFreeOneSuggested_AndNoMergeIntoTheOtherTeam()
    {
        var s = await NewTarget();
        var other = await s.Target.CreateTeamAsync("Alpha", ct: Ct);
        await Start(s);
        await s.Move.WaitAsync(MoveId);

        var ready = s.Cloud.Readies.Single();
        Assert.True(ready.Ok, string.Join(", ", ready.Failed));
        var teams = await s.Target.TeamsAsync(Ct);
        Assert.Equal(["Alpha", "Alpha (2)"], teams.Select(t => t.Name).Order(StringComparer.Ordinal));
        Assert.Equal("Alpha", teams.Single(t => t.Id == other).Name);
    }

    [Fact]
    public async Task Import_ATakenName_WithTheNameSent_IsRefused_WithNoOtherNameAndNoMergeIntoTheOtherTeam()
    {
        var s = await NewTarget();
        var other = await s.Target.CreateTeamAsync("Alpha", ct: Ct);
        await Start(s, name: "Alpha");
        await s.Move.WaitAsync(MoveId);

        var ready = s.Cloud.Readies.Single();
        Assert.False(ready.Ok);
        Assert.Equal(["name_taken"], ready.Failed);
        Assert.Equal("name_taken", ready.Reason);
        Assert.Equal("failed", s.Move.StateOf(MoveId));
        Assert.Equal((other, "Alpha"), (await s.Target.TeamsAsync(Ct)).Select(t => (t.Id, t.Name)).Single());
        Assert.Empty(Directory.GetFiles(s.StateDir, "*.package"));
    }

    [Fact]
    public async Task Import_WhenTheTargetAlreadyHoldsTheUid_IsRefused_AndTheExistingTeamIsLeftAlone()
    {
        var s = await NewTarget();
        await s.Target.ImportTeamAsync(s.PackageFile, null, Ct);
        await Start(s);
        await s.Move.WaitAsync(MoveId);

        var ready = Assert.Single(s.Cloud.Readies);
        Assert.False(ready.Ok);
        Assert.Equal(["uid_on_target"], ready.Failed);
        Assert.Equal("failed", s.Move.StateOf(MoveId));
        Assert.Equal("Alpha", Assert.Single(await s.Target.TeamsAsync(Ct)).Name);
        Assert.Empty(Directory.GetFiles(s.StateDir, "*.package"));
    }

    [Fact]
    public async Task Import_APartThatWasChanged_FailsTheMove_AndNothingIsImported()
    {
        var s = await NewTarget();
        s.Cloud.Parts[1][20] ^= 0xFF;
        await Start(s);
        await s.Move.WaitAsync(MoveId);

        var ready = Assert.Single(s.Cloud.Readies);
        Assert.False(ready.Ok);
        Assert.Equal(["bad_part"], ready.Failed);
        Assert.Empty(await s.Target.TeamsAsync(Ct));
        Assert.Empty(Directory.GetFiles(s.StateDir, "*.package"));
    }

    [Fact]
    public async Task Import_AWrongManifestHash_FailsTheMove_AndNothingIsImported()
    {
        var s = await NewTarget();
        await s.Move.ImportAsync(MoveId, Convert.ToBase64String(s.Key), 100, s.Parts, new string('0', 64));
        await s.Move.WaitAsync(MoveId);

        Assert.Equal(["hash_mismatch"], s.Cloud.Readies.Single().Failed);
        Assert.Empty(await s.Target.TeamsAsync(Ct));
    }

    [Fact]
    public async Task Import_AFailingDownload_IsTriedAgain_ThenFails()
    {
        var s = await NewTarget();
        s.Cloud.GetFailures = 2;
        await Start(s);
        await s.Move.WaitAsync(MoveId);
        Assert.True(s.Cloud.Readies.Single().Ok);
    }

    [Fact]
    public async Task Import_ARefusedRequest_IsBadRequest_AndStartsNothing()
    {
        var s = await NewTarget();
        Assert.Equal("bad_request", (await Assert.ThrowsAsync<MoveRefusal>(() => s.Move.ImportAsync("../x", Convert.ToBase64String(s.Key), 1, 1, "h"))).Code);
        Assert.Equal("bad_request", (await Assert.ThrowsAsync<MoveRefusal>(() => s.Move.ImportAsync(MoveId, "not base64!", 1, 1, "h"))).Code);
        Assert.Equal("bad_request", (await Assert.ThrowsAsync<MoveRefusal>(() => s.Move.ImportAsync(MoveId, Convert.ToBase64String(new byte[5]), 1, 1, "h"))).Code);
        Assert.Equal("none", s.Move.StateOf(MoveId));
    }

    [Fact]
    public async Task Cancel_WhileDownloading_StopsIt_LeavesNothing_AndIsSafeToRepeat()
    {
        var s = await NewTarget();
        s.Cloud.GetGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await Start(s);
        await s.Cloud.GetReached.Task.WaitAsync(Ct);

        Assert.Equal("restored", await s.Move.CancelAsync(MoveId, "person", Ct));
        Assert.Equal("restored", await s.Move.CancelAsync(MoveId, "person", Ct));
        Assert.Empty(await s.Target.TeamsAsync(Ct));
        Assert.Empty(Directory.GetFiles(s.StateDir, "*.package"));
        Assert.Empty(s.Cloud.Readies);
        Assert.Empty(s.Move.OpenMoveIds());
    }

    [Fact]
    public async Task Cancel_AfterStaged_RemovesTheStagedTeam_AndAMoveItNeverSawAnswersRestored()
    {
        var s = await NewTarget();
        await Start(s);
        await s.Move.WaitAsync(MoveId);
        Assert.Single(await s.Target.TeamsAsync(Ct));

        Assert.Equal("restored", await s.Move.CancelAsync(MoveId, "person", Ct));
        Assert.Empty(await s.Target.TeamsAsync(Ct));
        Assert.Equal("restored", await s.Move.CancelAsync("other0123456789abcdef0123456789ab", "x", Ct));
    }

    [Fact]
    public async Task Cancel_NeverRemovesATeamTheMoveDidNotMake()
    {
        var s = await NewTarget();
        await s.Target.ImportTeamAsync(s.PackageFile, null, Ct);
        await Start(s);
        await s.Move.WaitAsync(MoveId);
        await s.Move.CancelAsync(MoveId, "person", Ct);
        Assert.Equal("Alpha", Assert.Single(await s.Target.TeamsAsync(Ct)).Name);
    }

    [Fact]
    public async Task Activate_NeedsAStagedTeam_KeepsItPaused_AndIsSafeToRepeat_AndCancelIsRefusedAfterwards()
    {
        var s = await NewTarget();
        Assert.Equal("not_legal", Assert.Throws<MoveRefusal>(() => s.Move.Activate(MoveId)).Code);
        await Start(s);
        await s.Move.WaitAsync(MoveId);

        Assert.Equal("active", s.Move.Activate(MoveId));
        Assert.Equal("active", s.Move.Activate(MoveId));
        Assert.True(Assert.Single(await s.Target.TeamsAsync(Ct)).Paused);
        Assert.Empty(s.Move.OpenMoveIds());
        Assert.Equal("not_legal", (await Assert.ThrowsAsync<MoveRefusal>(() => s.Move.CancelAsync(MoveId, "late", Ct))).Code);
        Assert.Single(await s.Target.TeamsAsync(Ct));
    }

    [Fact]
    public async Task Recover_RemovesAMoveALostProcessLeftMidDownload_AndAStagedOneTheCloudForgot_ButKeepsAKnownStagedOne()
    {
        var s = await NewTarget();
        await Start(s);
        await s.Move.WaitAsync(MoveId);
        Assert.Empty(await s.Move.RecoverAsync(_ => Task.FromResult(true), Ct));
        Assert.Single(await s.Target.TeamsAsync(Ct));

        Assert.Equal([MoveId], await s.Move.RecoverAsync(_ => Task.FromResult(false), Ct));
        Assert.Empty(await s.Target.TeamsAsync(Ct));

        Directory.CreateDirectory(s.StateDir);
        var lost = "lost0123456789abcdef0123456789abc";
        File.WriteAllText(Path.Combine(s.StateDir, "in-" + lost + ".json"), new JsonObject { ["state"] = "downloading" }.ToJsonString());
        Assert.Equal([lost], await s.Move.RecoverAsync(_ => Task.FromResult(true), Ct));
        Assert.Equal("restored", s.Move.StateOf(lost));
    }

    [Fact]
    public async Task Preview_AsTarget_SaysWhetherTheUidAndKeyAreHere()
    {
        var s = await NewTarget();
        var before = await s.Move.PreviewAsync(s.Uid, "ALP", Ct);
        Assert.False(before["uidPresent"]!.GetValue<bool>());
        Assert.True(before["keyFree"]!.GetValue<bool>());
        Assert.True(before["freeBytes"]!.GetValue<long>() > 0);
        await s.Target.ImportTeamAsync(s.PackageFile, null, Ct);
        var key = (await s.Target.TeamKeysAsync(Ct)).Single().Key;
        var after = await s.Move.PreviewAsync(s.Uid, key, Ct);
        Assert.True(after["uidPresent"]!.GetValue<bool>());
        // Its own key is not taken by its own copy.
        Assert.True(after["keyFree"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Link_AnswersTheTargetMessages_OnlyWhileTeamMovesIsOn_AndNamesTheResultsAsTheContractDoes()
    {
        var s = await NewTarget();
        var on = false;
        var source = new TeamMoveSource(s.Target, new NoSourceCloud(), Path.Combine(_dir, "src-state"));
        var link = new TeamMoveLink(source, () => on, null, s.Move);

        var refused = await link.HandleAsync(new JsonObject { ["type"] = "teams.moveImport", ["id"] = "1", ["moveId"] = MoveId }, Ct);
        Assert.False(refused["ok"]!.GetValue<bool>());
        Assert.Equal("not_allowed", refused["reason"]!.GetValue<string>());
        Assert.Equal("none", s.Move.StateOf(MoveId));

        on = true;
        var accepted = await link.HandleAsync(new JsonObject
        {
            ["type"] = "teams.moveImport", ["id"] = "2", ["moveId"] = MoveId, ["contentKey"] = Convert.ToBase64String(s.Key),
            ["bytes"] = 1000L, ["parts"] = s.Parts, ["manifestHash"] = s.Hash,
        }, Ct);
        Assert.Equal("teams.moveImport.result", accepted["type"]!.GetValue<string>());
        Assert.True(accepted["accepted"]!.GetValue<bool>());
        await s.Move.WaitAsync(MoveId);

        var state = await link.HandleAsync(new JsonObject { ["type"] = "teams.moveState", ["id"] = "3", ["moveId"] = MoveId }, Ct);
        Assert.Equal("staged", state["state"]!.GetValue<string>());
        var early = await link.HandleAsync(new JsonObject { ["type"] = "teams.moveFinish", ["id"] = "x", ["moveId"] = MoveId }, Ct);
        Assert.Equal("not_legal", early["reason"]!.GetValue<string>());
        var activate = await link.HandleAsync(new JsonObject { ["type"] = "teams.moveActivate", ["id"] = "4", ["moveId"] = MoveId }, Ct);
        Assert.Equal("active", activate["state"]!.GetValue<string>());
        var preview = await link.HandleAsync(new JsonObject { ["type"] = "teams.movePreview", ["id"] = "5", ["teamUid"] = s.Uid, ["role"] = "target" }, Ct);
        Assert.True(preview["ok"]!.GetValue<bool>());
        Assert.True(preview["uidPresent"]!.GetValue<bool>());
        var asSource = await link.HandleAsync(new JsonObject { ["type"] = "teams.movePreview", ["id"] = "6", ["teamUid"] = s.Uid, ["role"] = "source" }, Ct);
        Assert.True(asSource["ok"]!.GetValue<bool>());
        Assert.True(asSource["found"]!.GetValue<bool>());
        Assert.False(asSource.ContainsKey("bytesEstimate"));
        Assert.True(asSource.ContainsKey("work"));
        Assert.Equal(0, asSource["runsNow"]!.GetValue<int>());
        Assert.True(asSource["repos"]!.GetValue<int>() >= 0);
        Assert.True(asSource["tables"]!.GetValue<int>() > 0);
        var running = await link.HandleAsync(new JsonObject { ["type"] = "teams.movePreview", ["id"] = "6a", ["moveId"] = MoveId, ["teamUid"] = s.Uid, ["role"] = "source" }, Ct);
        Assert.True(running["bytesEstimate"]!.GetValue<long>() >= 0);
        Assert.False(running.ContainsKey("work"));
        var neither = await link.HandleAsync(new JsonObject { ["type"] = "teams.movePreview", ["id"] = "6b", ["teamUid"] = s.Uid, ["role"] = "other" }, Ct);
        Assert.Equal("not_legal", neither["reason"]!.GetValue<string>());
        var cancel = await link.HandleAsync(new JsonObject { ["type"] = "teams.moveCancel", ["id"] = "7", ["moveId"] = MoveId }, Ct);
        Assert.Equal("not_legal", cancel["reason"]!.GetValue<string>());
    }

    [Fact]
    public async Task Link_OnConnect_ListsTheTargetsOpenMoves_AndTellsTheCloudOfALostDownload()
    {
        var s = await NewTarget();
        Directory.CreateDirectory(s.StateDir);
        File.WriteAllText(Path.Combine(s.StateDir, "in-" + MoveId + ".json"), new JsonObject { ["state"] = "importing" }.ToJsonString());
        var link = new TeamMoveLink(new TeamMoveSource(s.Target, new NoSourceCloud(), Path.Combine(_dir, "src-state")), () => true, null, s.Move) { AskWait = TimeSpan.FromMilliseconds(10) };
        var sent = new List<JsonObject>();
        await link.ConnectedAsync(m => { sent.Add(m); return Task.CompletedTask; }, Ct);

        Assert.Equal("move.ask", sent[0]["type"]!.GetValue<string>());
        Assert.Equal([MoveId], sent[0]["moveIds"]!.AsArray().Select(n => n!.GetValue<string>()).ToList());
        // Nobody answers move.ask.result: nothing the cloud may still know is cancelled, but a download without its key is lost.
        var lost = sent.Single(m => m["type"]!.GetValue<string>() == "move.ready");
        Assert.False(lost["ok"]!.GetValue<bool>());
        Assert.Equal("restarted", lost["failed"]![0]!.GetValue<string>());
        Assert.Equal("restored", s.Move.StateOf(MoveId));
    }

    // ---- the things to know about the move (the lines the import gives)

    private const string SignInLine = "Sign in to the agent CLIs this team uses, if they are not signed in here";

    /// <summary>What a delete does to the team's folder in the app: these engines have no repositories service, so it stays and the next import is refused.</summary>
    private void ClearTeamFolders() => TestFiles.DeleteTree(Path.Combine(_dir, "target", "teams"));

    private static string RecordOf(Setup s, string moveId = MoveId) => Path.Combine(s.StateDir, "in-" + moveId + ".json");

    [Fact]
    public async Task Notes_TheImportsLines_AreKeptBeforeItIsStaged_Logged_AndShownOnceActive_AlsoAfterARestart()
    {
        var s = await NewTarget();
        var atImported = "";
        s.Cloud.OnProgress = (state, done) => { if (state == "importing" && done == 100) atImported = File.ReadAllText(RecordOf(s)); };
        await s.Move.ImportAsync(MoveId, Convert.ToBase64String(s.Key), 1000, s.Parts, s.Hash, "Source PC");
        await s.Move.WaitAsync(MoveId);

        var kept = JsonNode.Parse(atImported)!;
        Assert.Equal("importing", kept["state"]!.GetValue<string>());
        Assert.Contains(SignInLine, kept["lines"]!.AsArray().Select(l => l!.GetValue<string>()));
        var team = Assert.Single(await s.Target.TeamsAsync(Ct));
        Assert.Equal(team.Id, kept["teamId"]!.GetValue<long>());
        Assert.Contains($"import Alpha: needs: {SignInLine}", _log);

        // Staged: not the person's team yet.
        s.Target.MovesIn = s.Move;
        Assert.Null(await s.Target.MoveNotesAsync(team.Id, Ct));
        s.Move.Activate(MoveId);
        var notes = await s.Target.MoveNotesAsync(team.Id, Ct);
        Assert.Equal("Source PC", notes!.From);
        Assert.Contains(SignInLine, notes.Lines);

        s.Target.MovesIn = new TeamMoveTarget(s.Target, s.Cloud, s.StateDir);
        Assert.Equal(notes.Lines, (await s.Target.MoveNotesAsync(team.Id, Ct))!.Lines);
    }

    [Fact]
    public async Task Notes_OfAMoveThatGivesItemsNewNumbers_SaySoFirst()
    {
        var s = await NewTarget(seedSource: (db, _) => new Yawble.Core.Board.BoardStore(db).AddItem("moved item", "", "Alpha"),
            seedTarget: db => new Yawble.Core.Board.BoardStore(db).AddItem("own item", "", null));
        await Start(s);
        await s.Move.WaitAsync(MoveId);
        s.Move.Activate(MoveId);
        s.Target.MovesIn = s.Move;
        var team = Assert.Single(await s.Target.TeamsAsync(Ct));

        var lines = (await s.Target.MoveNotesAsync(team.Id, Ct))!.Lines;

        Assert.StartsWith("Backlog number changed: 1 item of this team has a new number. It is 1 higher: B001 is now B002.", lines[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Notes_WithNoSourceName_AreFromAnotherComputer_AndDismissedForGood()
    {
        var s = await NewTarget();
        await Start(s);
        await s.Move.WaitAsync(MoveId);
        s.Move.Activate(MoveId);
        s.Target.MovesIn = s.Move;
        var team = Assert.Single(await s.Target.TeamsAsync(Ct));
        Assert.Equal("another computer", (await s.Target.MoveNotesAsync(team.Id, Ct))!.From);

        await s.Target.DismissMoveNotesAsync(team.Id, Ct);
        await s.Target.DismissMoveNotesAsync(team.Id, Ct);
        s.Move.Activate(MoveId);
        Assert.Null(await s.Target.MoveNotesAsync(team.Id, Ct));
        Assert.Null(new TeamMoveTarget(s.Target, s.Cloud, s.StateDir).NotesOf(s.Uid, team.Id));
        Assert.Equal("active", s.Move.StateOf(MoveId));
    }

    [Fact]
    public async Task Notes_GoWhenTheMoveFails_OrIsCancelled()
    {
        var s = await NewTarget();
        s.Cloud.OnProgress = (state, _) => { if (state == "verifying") throw new InvalidOperationException("stop"); };
        await Start(s);
        await s.Move.WaitAsync(MoveId);
        Assert.Equal("failed", s.Move.StateOf(MoveId));
        Assert.Empty(JsonNode.Parse(File.ReadAllText(RecordOf(s)))!["lines"]!.AsArray());
        Assert.Empty(await s.Target.TeamsAsync(Ct));

        s.Cloud.OnProgress = null;
        ClearTeamFolders();
        File.Delete(RecordOf(s));
        await Start(s);
        await s.Move.WaitAsync(MoveId);
        Assert.NotEmpty(JsonNode.Parse(File.ReadAllText(RecordOf(s)))!["lines"]!.AsArray());
        await s.Move.CancelAsync(MoveId, "person", Ct);
        Assert.Equal("restored", s.Move.StateOf(MoveId));
        Assert.Empty(JsonNode.Parse(File.ReadAllText(RecordOf(s)))!["lines"]!.AsArray());
    }

    [Fact]
    public async Task Notes_ATeamImportedFromAFile_AndOneDeletedAndImportedAgain_HaveNone()
    {
        var s = await NewTarget();
        s.Target.MovesIn = s.Move;
        var imported = await s.Target.ImportTeamAsync(s.PackageFile, null, Ct);
        Assert.NotEmpty(imported.Needs);
        Assert.Null(await s.Target.MoveNotesAsync(imported.TeamId, Ct));
        await s.Target.DeleteTeamAsync("Alpha", Ct);
        ClearTeamFolders();

        await Start(s);
        await s.Move.WaitAsync(MoveId);
        s.Move.Activate(MoveId);
        var moved = Assert.Single(await s.Target.TeamsAsync(Ct));
        Assert.NotNull(await s.Target.MoveNotesAsync(moved.Id, Ct));

        // The same uid under a new id: an import counts on from the highest id any team here ever had, the deleted one too.
        await s.Target.DeleteTeamAsync("Alpha", Ct);
        ClearTeamFolders();
        var again = await s.Target.ImportTeamAsync(s.PackageFile, null, Ct);
        Assert.True(again.TeamId > moved.Id);
        Assert.Null(await s.Target.MoveNotesAsync(again.TeamId, Ct));
    }

    private static void WriteRecord(Setup s, string moveId, JsonObject record)
    {
        Directory.CreateDirectory(s.StateDir);
        File.WriteAllText(RecordOf(s, moveId), record.ToJsonString());
    }

    private static JsonObject ActiveRecord(string uid, long teamId, string at, string line, string state = "active") => new()
    {
        ["state"] = state, ["team"] = "Alpha", ["uid"] = uid, ["from"] = "PC " + line, ["teamId"] = teamId, ["at"] = at, ["lines"] = new JsonArray(line),
    };

    [Fact]
    public async Task Notes_MatchByUidAndTeamId_TheNewestActiveMove_AndADismissClearsTheOlderToo()
    {
        var s = await NewTarget();
        var other = Guid.NewGuid().ToString("D");
        WriteRecord(s, "older0123456789", ActiveRecord(s.Uid, 7, "2026-12-01T10:00:00.0000000+00:00", "older"));
        WriteRecord(s, "newer0123456789", ActiveRecord(s.Uid, 7, "2026-12-02T10:00:00.0000000+00:00", "newer"));
        WriteRecord(s, "staged0123456789", ActiveRecord(s.Uid, 7, "2026-12-03T10:00:00.0000000+00:00", "staged", "staged"));
        WriteRecord(s, "uid00123456789", ActiveRecord(other, 7, "2026-12-04T10:00:00.0000000+00:00", "uid"));
        WriteRecord(s, "team0123456789", ActiveRecord(s.Uid, 8, "2026-12-05T10:00:00.0000000+00:00", "team"));

        var notes = s.Move.NotesOf(s.Uid.ToUpperInvariant(), 7)!;
        Assert.Equal("PC newer", notes.From);
        Assert.Equal(["newer"], notes.Lines);
        Assert.Null(s.Move.NotesOf(s.Uid, 9));
        Assert.Null(s.Move.NotesOf("", 7));

        s.Move.DismissNotes(s.Uid, 7);
        Assert.Null(s.Move.NotesOf(s.Uid, 7));
        Assert.Equal(["uid"], s.Move.NotesOf(other, 7)!.Lines);
        Assert.Equal(["team"], s.Move.NotesOf(s.Uid, 8)!.Lines);
    }

    [Fact]
    public async Task Notes_ARecordOfAnOlderVersionStillLoads_AndOneThatCannotBeReadIsPassedOver()
    {
        var s = await NewTarget();
        WriteRecord(s, "before0123456789", new JsonObject { ["state"] = "active", ["team"] = "Alpha", ["uid"] = s.Uid, ["from"] = "PC" });
        WriteRecord(s, "odd000123456789", new JsonObject { ["state"] = "active", ["uid"] = s.Uid, ["teamId"] = "x", ["at"] = 5, ["lines"] = "x" });
        File.WriteAllText(RecordOf(s, "broken0123456789"), "{ not json");
        File.WriteAllText(RecordOf(s, "twice00123456789"), "{\"state\":\"active\",\"state\":\"active\"}");
        Assert.Equal("active", s.Move.StateOf("before0123456789"));
        Assert.Equal("active", s.Move.StateOf("odd000123456789"));
        Assert.Null(s.Move.NotesOf(s.Uid, 7));

        WriteRecord(s, "good000123456789", ActiveRecord(s.Uid, 7, "not a time", "good"));
        WriteRecord(s, "locked0123456789", ActiveRecord(s.Uid, 7, "2026-12-02T10:00:00.0000000+00:00", "locked"));
        using (new FileStream(RecordOf(s, "locked0123456789"), FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Equal(["good"], s.Move.NotesOf(s.Uid, 7)!.Lines);
    }

    private sealed class NoSourceCloud : ITeamMoveCloud
    {
        public Task<IReadOnlyList<int>> BeginTransferAsync(string moveId, long storedBytes, int parts, CancellationToken ct) => throw new NotSupportedException();
        public Task PutPartAsync(string moveId, int n, byte[] stored, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<int>> SealAsync(string moveId, CancellationToken ct) => throw new NotSupportedException();
        public void Progress(string moveId, string state, long done, long total, string? note) { }
        public void Uploaded(MoveUploaded uploaded) { }
        public void KeyAnswered(string moveId, bool same) { }
        public void PairAnswered(string moveId, bool confirmed) { }
    }
}
