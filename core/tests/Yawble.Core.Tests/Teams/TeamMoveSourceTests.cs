using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Link;
using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Policy;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>The source side of a cloud team move: pause, export, upload in sealed parts; each step against a fake cloud, and a failure or a cancel at each step.</summary>
public class TeamMoveSourceTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string MoveId = "move0123456789abcdef0123456789ab";

    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-move-").FullName;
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

    private sealed class FakeBundler : ITeamRepoBundler
    {
        public bool FailBundle { get; set; }

        public RepoBundleInfo Bundle(string repoPath, string bundleFile)
        {
            if (FailBundle) throw new InvalidOperationException("git failed");
            File.WriteAllText(bundleFile, "bundle");
            return new RepoBundleInfo(new Dictionary<string, string> { ["main"] = "abc" }, null);
        }

        public void Restore(string bundleFile, string destPath, string? fromPart, string? toPart) => throw new NotSupportedException();
    }

    /// <summary>The cloud: holds parts in memory; each call can be made to fail or wait.</summary>
    private sealed class FakeCloud : ITeamMoveCloud
    {
        public Dictionary<int, byte[]> Parts { get; } = [];
        public List<string> Calls { get; } = [];
        public List<(string State, long Done, long Total, string? Note)> Progresses { get; } = [];
        public MoveUploaded? Told { get; private set; }
        /// <summary>Every time the key was told, in order.</summary>
        public List<MoveUploaded> ToldAll { get; } = [];
        public bool FailUploaded { get; set; }
        /// <summary>Holds the seal, whatever is cancelled meanwhile: the upload then ends as if nothing had happened.</summary>
        public TaskCompletionSource? SealGate { get; set; }
        public TaskCompletionSource SealReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public HashSet<int> AlreadyHeld { get; } = [];
        public string? FailBegin { get; set; }
        public int PutFailures { get; set; }
        public int PutTimeouts { get; set; }
        public bool PutAlwaysFails { get; set; }
        public int SealIncomplete { get; set; }
        public TaskCompletionSource? PutGate { get; set; }
        public TaskCompletionSource PutReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public long BeganBytes { get; private set; }
        public int BeganParts { get; private set; }

        public Task<IReadOnlyList<int>> BeginTransferAsync(string moveId, long storedBytes, int parts, CancellationToken ct)
        {
            Calls.Add("begin");
            if (FailBegin is { } code) throw new MoveRefusal(code, "the cloud refused");
            BeganBytes = storedBytes;
            BeganParts = parts;
            return Task.FromResult<IReadOnlyList<int>>(Enumerable.Range(1, parts).Where(n => !AlreadyHeld.Contains(n)).ToList());
        }

        public async Task PutPartAsync(string moveId, int n, byte[] stored, CancellationToken ct)
        {
            Calls.Add("put" + n);
            PutReached.TrySetResult();
            if (PutGate is { } gate) await gate.Task.WaitAsync(ct);
            if (PutAlwaysFails) throw new HttpRequestException("network");
            if (PutFailures > 0) { PutFailures--; throw new HttpRequestException("network"); }
            // The HTTP client's timeout: a cancel exception that nobody asked for.
            if (PutTimeouts > 0) { PutTimeouts--; throw new TaskCanceledException("timed out", new TimeoutException()); }
            Parts[n] = stored;
        }

        public async Task<IReadOnlyList<int>> SealAsync(string moveId, CancellationToken ct)
        {
            Calls.Add("seal");
            SealReached.TrySetResult();
            if (SealGate is { } gate) await gate.Task;
            if (SealIncomplete > 0) { SealIncomplete--; return [1]; }
            return [];
        }

        public void Progress(string moveId, string state, long done, long total, string? note) => Progresses.Add((state, done, total, note));
        public void Uploaded(MoveUploaded uploaded)
        {
            if (FailUploaded) throw new InvalidOperationException("not sent");
            Told = uploaded;
            ToldAll.Add(uploaded);
        }
        public void KeyAnswered(string moveId, bool same) => Calls.Add("key " + same);
        public void PairAnswered(string moveId, bool confirmed) => Calls.Add("pair " + confirmed);
    }

    private sealed record Setup(BusEngine Engine, FakeBundler Git, FakeCloud Cloud, TeamMoveSource Source, string Uid, long TeamId, string StateDir, string TeamRoot);

    private async Task<Setup> NewSource(int extraMegabytes = 0)
    {
        var root = Path.Combine(_dir, "pc");
        Directory.CreateDirectory(root);
        var db = new TempDb();
        var git = new FakeBundler();
        var engine = new BusEngine(new BusStore(db.ConnectionString) { AppDataRoot = root }, new ScriptedRunner(),
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false })
        { DrainPoll = TimeSpan.FromMilliseconds(10), TeamBundler = git };
        engine.Audit = new Yawble.Core.Provenance.AuditLog(db.ConnectionString);
        await engine.StartAsync(Ct);
        _dbs.Add(db);
        _dbs.Add(new Disposer(() => engine.DisposeAsync().AsTask().GetAwaiter().GetResult()));
        var id = await engine.CreateTeamAsync("Alpha", ct: Ct);
        await engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        using var c = Yawble.Core.Storage.Db.Open(db.ConnectionString);
        var uid = TeamKeys.UidOf((byte[])c.Scalar("SELECT uid FROM teams WHERE id = $id;", ("$id", id))!).ToString("D");
        var folder = c.ScalarString("SELECT folder FROM teams WHERE id = $id;", ("$id", id))!;
        var teamRoot = Path.Combine(root, "teams", folder);
        Directory.CreateDirectory(Path.Combine(teamRoot, "documents"));
        File.WriteAllText(Path.Combine(teamRoot, "documents", "notes.md"), "# notes");
        if (extraMegabytes > 0)
        {
            var big = new byte[extraMegabytes * 1024 * 1024];
            RandomNumberGenerator.Fill(big);
            File.WriteAllBytes(Path.Combine(teamRoot, "documents", "big.bin"), big);
        }
        var cloud = new FakeCloud();
        var stateDir = Path.Combine(root, "data", "moves");
        var source = new TeamMoveSource(engine, cloud, stateDir) { ProgressInterval = TimeSpan.Zero };
        return new Setup(engine, git, cloud, source, uid, id, stateDir, teamRoot);
    }

    private static async Task<bool> PausedAsync(Setup s) => (await s.Engine.TeamsAsync(Ct)).Single().Paused;

    private static async Task Frozen(Setup s)
    {
        var (state, _) = await s.Source.BeginAsync(MoveId, s.Uid, "Other PC", Ct);
        for (var i = 0; i < 200 && state != "frozen"; i++)
        {
            await Task.Delay(20, Ct);
            state = (await s.Source.BeginAsync(MoveId, s.Uid, "Other PC", Ct)).State;
        }
        Assert.Equal("frozen", state);
    }

    private static byte[] Reassemble(Setup s)
    {
        using var all = new MemoryStream();
        // The key is in the Uploaded message the cloud got; parts are opened with it.
        var key = Convert.FromBase64String(s.Cloud.Told!.ContentKey);
        var total = s.Cloud.Told.Parts;
        for (var n = 1; n <= total; n++) all.Write(TeamMoveParts.Open(key, MoveId, n, total, s.Cloud.Parts[n]));
        return all.ToArray();
    }

    [Fact]
    public async Task Begin_PausesAndDrains_AnswersFrozen_AndAnswersTheSameOnARepeat()
    {
        var s = await NewSource();
        Assert.False(await PausedAsync(s));
        await Frozen(s);
        Assert.True(await PausedAsync(s));
        Assert.Equal("frozen", (await s.Source.BeginAsync(MoveId, s.Uid, "Other PC", Ct)).State);
        Assert.Equal("moving:frozen", s.Source.StateOf(MoveId));
    }

    [Fact]
    public async Task Begin_RefusesAnUnknownUid_ABadMoveId_AndASecondMoveOnTheSameTeam()
    {
        var s = await NewSource();
        var gone = await Assert.ThrowsAsync<MoveRefusal>(() => s.Source.BeginAsync(MoveId, Guid.NewGuid().ToString("D"), "x", Ct));
        Assert.Equal("not_found", gone.Code);
        Assert.Equal("bad_request", (await Assert.ThrowsAsync<MoveRefusal>(() => s.Source.BeginAsync("../x", s.Uid, "x", Ct))).Code);
        await Frozen(s);
        var other = await Assert.ThrowsAsync<MoveRefusal>(() => s.Source.BeginAsync("other0123456789abcdef0123456789ab", s.Uid, "x", Ct));
        Assert.Equal("move_open", other.Code);
    }

    [Fact]
    public async Task Preview_AnswersTheRealNumbers_AndFoundFalseForAnUnknownUid()
    {
        var s = await NewSource();
        Assert.False((await s.Source.PreviewAsync(s.Uid, Ct)).ContainsKey("bytesEstimate"));
        var p = await s.Source.PreviewAsync(s.Uid, Ct, moveId: MoveId);
        Assert.True(p["found"]!.GetValue<bool>());
        Assert.True(p["bytesEstimate"]!.GetValue<long>() >= "# notes".Length);
        Assert.Equal(0, p["runsNow"]!.GetValue<int>());
        Assert.True(p["tables"]!.GetValue<int>() > 0);
        Assert.NotNull(p["repos"]);
        Assert.False((await s.Source.PreviewAsync(Guid.NewGuid().ToString("D"), Ct))["found"]!.GetValue<bool>());
        Assert.Equal("bad_request", (await Assert.ThrowsAsync<MoveRefusal>(() => s.Source.PreviewAsync("x", Ct))).Code);
        Assert.False(await PausedAsync(s));
    }

    [Fact]
    public async Task Finish_WritesOneAuditLine_AndMarksTheTeamMovedAway()
    {
        var s = await NewSource();
        await Frozen(s);
        await s.Source.ExportAsync(MoveId, Ct);
        await s.Source.WaitAsync(MoveId);
        Assert.Empty(s.Source.MovedAway());
        await s.Source.FinishAsync(MoveId, Ct);
        await s.Source.FinishAsync(MoveId, Ct);
        Assert.Equal("Other PC", s.Source.MovedAway()[s.Uid].Computer);

        // A record of an older version has no code, and one that is no code reads as none.
        var file = Path.Combine(s.StateDir, MoveId + ".json");
        var record = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        Assert.True(record.Remove("checkCode"));
        File.WriteAllText(file, record.ToJsonString());
        Assert.Equal(new MovedTo("Other PC", null), s.Source.MovedAway()[s.Uid]);
        record["checkCode"] = 5;
        File.WriteAllText(file, record.ToJsonString());
        Assert.Equal(new MovedTo("Other PC", null), s.Source.MovedAway()[s.Uid]);

        // A team that moved away twice: the last move's computer and code, whatever the ids are.
        record["target"] = "Older PC";
        record["checkCode"] = "AAAAAAAAAAAAAAAAAAAA";
        var older = Path.Combine(s.StateDir, "zzzz0123456789.json");
        File.WriteAllText(older, record.ToJsonString());
        File.SetLastWriteTimeUtc(older, DateTime.UtcNow.AddDays(-1));
        Assert.Equal("Other PC", s.Source.MovedAway()[s.Uid].Computer);
        var lines = s.Engine.Audit!.Recent().Where(r => r.Method == "teams.movedOut").ToList();
        Assert.Single(lines);
        Assert.Equal("moved out to Other PC", lines[0].Outcome);
    }

    [Fact]
    public async Task MovedAway_TakesTheNewestMoveByTheTimeInTheRecord_NotByTheFileTime()
    {
        var s = await NewSource();
        Directory.CreateDirectory(s.StateDir);
        void Write(string id, string target, string? movedAt, int fileDaysAgo)
        {
            var file = Path.Combine(s.StateDir, id + ".json");
            var record = new JsonObject { ["teamId"] = s.TeamId, ["team"] = "Alpha", ["uid"] = s.Uid, ["target"] = target, ["state"] = "moved" };
            if (movedAt is not null) record["movedAt"] = movedAt;
            File.WriteAllText(file, record.ToJsonString());
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-fileDaysAgo));
        }

        // The file times are the other way round than the moves were.
        Write("first00123456789", "First PC", "2026-12-01T10:00:00.0000000+00:00", 1);
        Write("second0123456789", "Second PC", "2026-12-02T10:00:00.0000000+00:00", 5);
        Assert.Equal("Second PC", s.Source.MovedAway()[s.Uid].Computer);

        // Records without a time, or with one that cannot be read, are older than those, however new their files are.
        Write("before0123456789", "Before PC", null, 0);
        Write("odd000123456789a", "Odd PC", "yesterday", 0);
        Assert.Equal("Second PC", s.Source.MovedAway()[s.Uid].Computer);

        // Among themselves the file time decides.
        File.Delete(Path.Combine(s.StateDir, "first00123456789.json"));
        File.Delete(Path.Combine(s.StateDir, "second0123456789.json"));
        Write("before0123456789", "Before PC", null, 1);
        Write("odd000123456789a", "Odd PC", "yesterday", 3);
        Assert.Equal("Before PC", s.Source.MovedAway()[s.Uid].Computer);
    }

    [Fact]
    public async Task Finish_KeepsTheTimeOfTheMove_AndARepeatDoesNotChangeIt()
    {
        var s = await NewSource();
        await Frozen(s);
        await s.Source.ExportAsync(MoveId, Ct);
        await s.Source.WaitAsync(MoveId);
        await s.Source.FinishAsync(MoveId, Ct);
        string? MovedAt() => JsonNode.Parse(File.ReadAllText(Path.Combine(s.StateDir, MoveId + ".json")))!["movedAt"]?.GetValue<string>();
        var at = MovedAt();
        Assert.NotNull(at);
        await s.Source.FinishAsync(MoveId, Ct);
        Assert.Equal(at, MovedAt());
    }

    [Fact]
    public async Task Export_AgainAfterTheUpload_AnswersOk_AndStartsNothing()
    {
        var s = await NewSource();
        await Frozen(s);
        await s.Source.ExportAsync(MoveId, Ct);
        await s.Source.WaitAsync(MoveId);
        var told = s.Cloud.Told;

        Assert.True(await s.Source.ExportAsync(MoveId, Ct));
        await s.Source.WaitAsync(MoveId);

        Assert.Equal(["begin", "put1", "seal"], s.Cloud.Calls);
        Assert.Same(told, s.Cloud.Told);
        Assert.Equal("uploaded", s.Source.StateOf(MoveId));
    }

    private async Task<Setup> UploadedMove()
    {
        var s = await NewSource();
        await Frozen(s);
        await s.Source.ExportAsync(MoveId, Ct);
        await s.Source.WaitAsync(MoveId);
        Assert.Equal("uploaded", s.Source.StateOf(MoveId));
        Assert.Single(s.Cloud.ToldAll);
        return s;
    }

    /// <summary>Writes the record back to uploaded, so that only a message still in memory decides whether the key is sent again.</summary>
    private static void RecordAsUploaded(Setup s)
    {
        var file = Path.Combine(s.StateDir, MoveId + ".json");
        var record = JsonNode.Parse(File.ReadAllText(file))!;
        record["state"] = "uploaded";
        File.WriteAllText(file, record.ToJsonString());
    }

    [Fact]
    public async Task Recover_OfAnUploadedMove_SendsTheSameKeyAgain_AtEveryConnect_AndWritesItNowhere()
    {
        var s = await UploadedMove();
        var told = s.Cloud.Told!;
        Assert.True(told is { Bytes: > 0, Parts: 1, ContentKey.Length: 44, ManifestHash.Length: 64 });

        await s.Source.RecoverAsync(_ => Task.FromResult(true), Ct);
        Assert.Equal([told, told], s.Cloud.ToldAll);
        await s.Source.RecoverAsync(_ => Task.FromResult(true), Ct);
        Assert.Equal([told, told, told], s.Cloud.ToldAll);

        Assert.Equal("uploaded", s.Source.StateOf(MoveId));
        Assert.True(await PausedAsync(s));
        var files = Directory.GetFiles(s.StateDir, "*", SearchOption.AllDirectories);
        Assert.NotEmpty(files);
        Assert.All(files, f => Assert.DoesNotContain(told.ContentKey, File.ReadAllText(f)));
        Assert.All(s.Engine.Audit!.Recent(), r => Assert.DoesNotContain(told.ContentKey, r.ToString()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Connected_SendsTheKeyAgain_WhenTheCloudKnowsTheMoveOrDoesNotAnswer(bool answers)
    {
        var s = await UploadedMove();
        var link = new TeamMoveLink(s.Source, () => true) { AskWait = answers ? TimeSpan.FromSeconds(30) : TimeSpan.FromMilliseconds(20) };
        await link.ConnectedAsync(m =>
        {
            if (answers) link.HandleAskResult(new JsonObject { ["moveIds"] = m["moveIds"]!.DeepClone() });
            return Task.CompletedTask;
        }, Ct);
        Assert.Equal([s.Cloud.Told!, s.Cloud.Told!], s.Cloud.ToldAll);
    }

    [Fact]
    public async Task Recover_OfAnUploadedMoveTheCloudDoesNotKnow_SendsNothing()
    {
        var s = await UploadedMove();
        await s.Source.RecoverAsync(_ => Task.FromResult(false), Ct);
        Assert.Single(s.Cloud.ToldAll);
        Assert.Equal("uploaded", s.Source.StateOf(MoveId));
    }

    [Fact]
    public async Task Recover_AfterARestart_HasNoKeyToSend()
    {
        var s = await UploadedMove();
        var again = new TeamMoveSource(s.Engine, s.Cloud, s.StateDir);
        await again.RecoverAsync(_ => Task.FromResult(true), Ct);
        Assert.Single(s.Cloud.ToldAll);
        Assert.Equal("uploaded", again.StateOf(MoveId));
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("finish")]
    public async Task Recover_AfterTheMoveEnded_SendsNothing_AndTheKeyIsGoneFromMemory(string end)
    {
        var s = await UploadedMove();
        if (end == "cancel") await s.Source.CancelAsync(MoveId, "person", Ct);
        else await s.Source.FinishAsync(MoveId, Ct);
        await s.Source.RecoverAsync(_ => Task.FromResult(true), Ct);
        Assert.Single(s.Cloud.ToldAll);
        RecordAsUploaded(s);
        await s.Source.RecoverAsync(_ => Task.FromResult(true), Ct);
        Assert.Single(s.Cloud.ToldAll);
    }

    [Fact]
    public async Task Recover_AfterTheUploadFailedAtItsEnd_SendsNothing_AndTheKeyIsGoneFromMemory()
    {
        var s = await NewSource();
        await Frozen(s);
        s.Cloud.FailUploaded = true;
        await s.Source.ExportAsync(MoveId, Ct);
        await s.Source.WaitAsync(MoveId);
        Assert.Equal("failed", s.Source.StateOf(MoveId));
        s.Cloud.FailUploaded = false;
        RecordAsUploaded(s);
        await s.Source.RecoverAsync(_ => Task.FromResult(true), Ct);
        Assert.Empty(s.Cloud.ToldAll);
    }

    [Fact]
    public async Task Cancel_WhileTheUploadIsJustEnding_LeavesNoKeyInMemory()
    {
        var s = await NewSource();
        await Frozen(s);
        s.Cloud.SealGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await s.Source.ExportAsync(MoveId, Ct);
        await s.Cloud.SealReached.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var cancel = s.Source.CancelAsync(MoveId, "person", Ct);
        s.Cloud.SealGate.SetResult();
        Assert.Equal("restored", await cancel);
        Assert.Equal("restored", s.Source.StateOf(MoveId));
        Assert.False(await PausedAsync(s));
        var told = s.Cloud.ToldAll.Count; // the ending upload may still have told it once
        RecordAsUploaded(s);
        await s.Source.RecoverAsync(_ => Task.FromResult(true), Ct);
        Assert.Equal(told, s.Cloud.ToldAll.Count);
    }

    [Fact]
    public async Task Recover_WhoseMoveIsCancelledWhileTheCloudIsAsked_SendsNothing()
    {
        var s = await UploadedMove();
        await s.Source.RecoverAsync(async _ => { await s.Source.CancelAsync(MoveId, "person", Ct); return true; }, Ct);
        Assert.Single(s.Cloud.ToldAll);
    }

    /// <summary>A clock whose next reading waits: the source reads it under its lock, so the lock is held as long.</summary>
    private sealed class HoldingClock : TimeProvider
    {
        private int _armed;
        public ManualResetEventSlim Reached { get; } = new();
        public ManualResetEventSlim Go { get; } = new();
        public void Arm() => Volatile.Write(ref _armed, 1);

        public override DateTimeOffset GetUtcNow()
        {
            if (Interlocked.Exchange(ref _armed, 0) == 1) { Reached.Set(); Go.Wait(TimeSpan.FromSeconds(30)); }
            return base.GetUtcNow();
        }
    }

    [Theory]
    [InlineData("uploaded")]
    [InlineData("restored")]
    public async Task Export_ThatWaitsForTheLock_GoesByTheStateAtItsTurn(string meanwhile)
    {
        var s = await NewSource();
        await Frozen(s);
        var clock = new HoldingClock();
        s.Source.Clock = clock;
        clock.Arm();
        var holder = Task.Run(() => s.Source.PendingKeyChecksAsync(Ct), Ct);
        Assert.True(clock.Reached.Wait(TimeSpan.FromSeconds(30), Ct));

        // The second call is made while the record still says frozen; what the first one did is written before its turn comes.
        Exception? refused = null;
        var ok = false;
        var second = new Thread(() => { try { ok = s.Source.ExportAsync(MoveId).GetAwaiter().GetResult(); } catch (Exception e) { refused = e; } });
        second.Start();
        Assert.True(SpinWait.SpinUntil(() => (second.ThreadState & ThreadState.WaitSleepJoin) != 0, TimeSpan.FromSeconds(30)));
        var file = Path.Combine(s.StateDir, MoveId + ".json");
        var record = JsonNode.Parse(File.ReadAllText(file))!;
        record["state"] = meanwhile;
        File.WriteAllText(file, record.ToJsonString());
        clock.Go.Set();
        Assert.True(second.Join(TimeSpan.FromSeconds(30)));
        await holder;
        await s.Source.WaitAsync(MoveId);

        if (meanwhile == "uploaded") Assert.True(ok);
        else Assert.Equal("not_legal", Assert.IsType<MoveRefusal>(refused).Code);
        Assert.Empty(s.Cloud.Calls);
        Assert.Equal(meanwhile, s.Source.StateOf(MoveId));
    }

    [Fact]
    public async Task Export_BeforeFrozen_IsNotLegal_AndForAnUnknownMove()
    {
        var s = await NewSource();
        Assert.Equal("not_legal", (await Assert.ThrowsAsync<MoveRefusal>(() => s.Source.ExportAsync(MoveId, Ct))).Code);
    }

    [Fact]
    public async Task Finish_ArchivesTheTeamOnlyAfterTheUpload_AndIsSafeToRepeat()
    {
        var s = await NewSource();
        await Frozen(s);
        Assert.Equal("not_legal", (await Assert.ThrowsAsync<MoveRefusal>(() => s.Source.FinishAsync(MoveId, Ct))).Code);
        await s.Source.ExportAsync(MoveId, Ct);
        await s.Source.WaitAsync(MoveId);
        Assert.False((await s.Engine.TeamsAsync(Ct)).Single().Archived);

        Assert.Equal("moved", await s.Source.FinishAsync(MoveId, Ct));
        Assert.Equal("moved", await s.Source.FinishAsync(MoveId, Ct));
        Assert.True((await s.Engine.TeamsAsync(Ct)).Single().Archived);
        Assert.Equal("moved", s.Source.StateOf(MoveId));
        Assert.Empty(s.Source.OpenMoveIds());
        // A moved team is not put back by a late cancel's recovery.
        Assert.Equal("restored", await s.Source.CancelAsync(MoveId, "late", Ct));
        Assert.True((await s.Engine.TeamsAsync(Ct)).Single().Archived);
    }

    [Fact]
    public async Task ExportAndUpload_SendsSealedParts_TheTargetCanOpen_AndTheTeamStaysFrozen()
    {
        var s = await NewSource();
        await Frozen(s);
        Assert.True(await s.Source.ExportAsync(MoveId, Ct));
        await s.Source.WaitAsync(MoveId);

        Assert.Equal("uploaded", s.Source.StateOf(MoveId));
        Assert.True(await PausedAsync(s));
        Assert.Equal(["begin", "put1", "seal"], s.Cloud.Calls);
        Assert.Equal(s.Cloud.BeganBytes, s.Cloud.Parts.Values.Sum(p => (long)p.Length));
        Assert.All(s.Cloud.Parts.Values, p => Assert.True(p.Length <= 4 * 1024 * 1024 + 64));
        var told = s.Cloud.Told!;
        Assert.Equal(1, told.Parts);
        var package = Reassemble(s);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(package)).ToLowerInvariant(), told.ManifestHash);
        using var zip = new ZipArchive(new MemoryStream(package));
        Assert.NotNull(zip.GetEntry("manifest.json"));
        Assert.Contains(s.Cloud.Progresses, p => p.State == "exporting");
        Assert.Contains(s.Cloud.Progresses, p => p.State == "uploading" && p.Done == p.Total);
        Assert.DoesNotContain(s.Cloud.Progresses, p => p.State == "failed");
        Assert.Empty(Directory.GetFiles(s.StateDir, "*.package"));
        // The key is told to the cloud for the target only; no progress line or state file carries it.
        Assert.DoesNotContain(told.ContentKey, string.Concat(s.Cloud.Progresses.Select(p => p.Note)));
        Assert.DoesNotContain(told.ContentKey, File.ReadAllText(Path.Combine(s.StateDir, MoveId + ".json")));
    }

    [Fact]
    public async Task Upload_OfSeveralParts_SendsOnlyWhatTheCloudMisses_AndAPartMovedToAnotherPlaceDoesNotOpen()
    {
        var s = await NewSource(extraMegabytes: 9);
        s.Cloud.AlreadyHeld.Add(1);
        await Frozen(s);
        await s.Source.ExportAsync(MoveId, Ct);
        await s.Source.WaitAsync(MoveId);

        Assert.Equal("uploaded", s.Source.StateOf(MoveId));
        Assert.True(s.Cloud.BeganParts >= 3);
        Assert.DoesNotContain("put1", s.Cloud.Calls);
        Assert.Contains("put2", s.Cloud.Calls);
        var key = Convert.FromBase64String(s.Cloud.Told!.ContentKey);
        Assert.ThrowsAny<CryptographicException>(() => TeamMoveParts.Open(key, MoveId, 3, s.Cloud.BeganParts, s.Cloud.Parts[2]));
        Assert.ThrowsAny<CryptographicException>(() => TeamMoveParts.Open(key, MoveId, 2, s.Cloud.BeganParts + 1, s.Cloud.Parts[2]));
    }

    [Fact]
    public async Task Upload_RetriesAFailingPart_ThenSucceeds()
    {
        var s = await NewSource();
        s.Cloud.PutFailures = 2;
        await Frozen(s);
        await s.Source.ExportAsync(MoveId, Ct);
        await s.Source.WaitAsync(MoveId);
        Assert.Equal("uploaded", s.Source.StateOf(MoveId));
        Assert.Equal(["begin", "put1", "put1", "put1", "seal"], s.Cloud.Calls);
    }

    [Fact]
    public async Task Upload_SealIncomplete_SendsTheMissingPartAgain_ThenSeals()
    {
        var s = await NewSource();
        s.Cloud.SealIncomplete = 1;
        await Frozen(s);
        await s.Source.ExportAsync(MoveId, Ct);
        await s.Source.WaitAsync(MoveId);
        Assert.Equal("uploaded", s.Source.StateOf(MoveId));
        Assert.Equal(["begin", "put1", "seal", "put1", "seal"], s.Cloud.Calls);
    }

    private async Task AssertRolledBack(Setup s, string reasonPart)
    {
        Assert.Equal("failed", s.Source.StateOf(MoveId));
        Assert.False(await PausedAsync(s));
        Assert.Empty(Directory.GetFiles(s.StateDir, "*.package"));
        var last = s.Cloud.Progresses.Last();
        Assert.Equal("failed", last.State);
        Assert.Contains(reasonPart, last.Note);
        Assert.Null(s.Cloud.Told);
    }

    [Fact]
    public async Task Failure_OfTheExport_ResumesTheTeam_AndTellsTheCloudToDropTheMove()
    {
        var s = await NewSource();
        s.Git.FailBundle = true;
        // A team with a repository so the bundler runs.
        Directory.CreateDirectory(Path.Combine(s.TeamRoot, "repo"));
        using (var c = Yawble.Core.Storage.Db.Open(((TempDb)_dbs[0]).ConnectionString))
            c.Exec("INSERT INTO team_repos (team_id, path, managed, base_branch, created_at) VALUES ($id, 'repo', 1, 'main', 't');", ("$id", s.TeamId));
        await Frozen(s);
        await s.Source.ExportAsync(MoveId, Ct);
        await s.Source.WaitAsync(MoveId);
        await AssertRolledBack(s, "not exported");
        Assert.Empty(s.Cloud.Calls);
    }

    [Fact]
    public async Task Failure_OfTheTransferBegin_TooLarge_ResumesTheTeam_AndTellsTheCloud()
    {
        var s = await NewSource();
        s.Cloud.FailBegin = "too_large";
        await Frozen(s);
        await s.Source.ExportAsync(MoveId, Ct);
        await s.Source.WaitAsync(MoveId);
        await AssertRolledBack(s, "the cloud refused");
        Assert.Equal(["begin"], s.Cloud.Calls);
    }

    [Fact]
    public async Task Failure_OfAPart_AfterTheRetries_ResumesTheTeam_AndTellsTheCloud()
    {
        var s = await NewSource();
        s.Cloud.PutAlwaysFails = true;
        await Frozen(s);
        await s.Source.ExportAsync(MoveId, Ct);
        await s.Source.WaitAsync(MoveId);
        await AssertRolledBack(s, "network");
        Assert.Equal(3, s.Cloud.Calls.Count(c => c == "put1"));
        Assert.DoesNotContain("seal", s.Cloud.Calls);
    }

    [Fact]
    public async Task ATimeoutOfTheHttpClient_IsNotACancel_ItIsRepeated()
    {
        var s = await NewSource();
        s.Cloud.PutTimeouts = 2;
        await Frozen(s);
        await s.Source.ExportAsync(MoveId, Ct);
        await s.Source.WaitAsync(MoveId);
        Assert.Equal("uploaded", s.Source.StateOf(MoveId));
        Assert.Equal(3, s.Cloud.Calls.Count(c => c == "put1"));
        Assert.NotNull(s.Cloud.Told);
    }

    [Fact]
    public async Task AMoveThatKeepsTimingOut_IsNotTakenForACancel_ItFailsAndResumesTheTeam()
    {
        var s = await NewSource();
        s.Cloud.PutTimeouts = 100;
        await Frozen(s);
        await s.Source.ExportAsync(MoveId, Ct);
        await s.Source.WaitAsync(MoveId);
        // Not taken for a cancel: the team is back, the move failed and the cloud was told.
        await AssertRolledBack(s, "timed out");
    }

    [Fact]
    public async Task ASiteThatStaysBusy_FailsTheMoveAfterThirtyMinutes_PutsTheTeamBack_AndSaysSoPlainly()
    {
        var s = await NewSource();
        var clock = new StepClock();
        var told = new List<JsonObject>();
        var retry = new MoveRetry { Clock = clock, Random = () => 0.5, Delay = (span, _) => { clock.Advance(span); return Task.CompletedTask; } };
        var busy = new FakeHandler(_ => new HttpResponseMessage((HttpStatusCode)503)
        {
            Content = new StringContent("{\"error\":\"busy\",\"message\":\"The site is busy.\"}", Encoding.UTF8, "application/json"),
        });
        var cloud = new HttpTeamMoveCloud(new HttpClient(busy), () => (new Uri("https://site.test/"), "inst.secret"), told.Add, retry);
        var source = new TeamMoveSource(s.Engine, cloud, s.StateDir) { ProgressInterval = TimeSpan.Zero };
        await Frozen(s);
        await source.ExportAsync(MoveId, Ct);
        await source.WaitAsync(MoveId);

        Assert.Equal("failed", source.StateOf(MoveId));
        Assert.False(await PausedAsync(s));
        Assert.Empty(Directory.GetFiles(s.StateDir, "*.package"));
        var last = told.Last(m => m["type"]!.GetValue<string>() == "move.progress");
        Assert.Equal("failed", last["state"]!.GetValue<string>());
        Assert.Contains("too busy for 30 minutes", last["note"]!.GetValue<string>());
        Assert.All(busy.Seen, r => Assert.EndsWith("/transfer", r.Path));
    }

    [Fact]
    public async Task ACancelWhileTheMoveWaitsForTheSite_EndsTheWaitAtOnce_AndPutsTheTeamBack()
    {
        var s = await NewSource();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retry = new MoveRetry { Delay = async (_, ct) => { waiting.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); } };
        var busy = new FakeHandler(_ => new HttpResponseMessage((HttpStatusCode)503));
        var told = new List<JsonObject>();
        var cloud = new HttpTeamMoveCloud(new HttpClient(busy), () => (new Uri("https://site.test/"), "inst.secret"), told.Add, retry);
        var source = new TeamMoveSource(s.Engine, cloud, s.StateDir) { ProgressInterval = TimeSpan.Zero };
        await Frozen(s);
        await source.ExportAsync(MoveId, Ct);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);

        Assert.Equal("restored", await source.CancelAsync(MoveId, "person", Ct));
        await source.WaitAsync(MoveId);
        Assert.Equal("restored", source.StateOf(MoveId));
        Assert.False(await PausedAsync(s));
        Assert.DoesNotContain(told, m => m["state"]?.GetValue<string>() == "failed");
    }

    [Fact]
    public async Task Failure_WhenTheCloudNeverHasAllParts_ResumesTheTeam()
    {
        var s = await NewSource();
        s.Cloud.SealIncomplete = 10;
        await Frozen(s);
        await s.Source.ExportAsync(MoveId, Ct);
        await s.Source.WaitAsync(MoveId);
        await AssertRolledBack(s, "still misses");
    }

    [Fact]
    public async Task Cancel_WhileFrozen_ResumesTheTeam_AndRepeats()
    {
        var s = await NewSource();
        await Frozen(s);
        Assert.Equal("restored", await s.Source.CancelAsync(MoveId, "person", Ct));
        Assert.False(await PausedAsync(s));
        Assert.Equal("restored", await s.Source.CancelAsync(MoveId, "person", Ct));
        Assert.Equal("restored", s.Source.StateOf(MoveId));
        Assert.Equal("restored", await s.Source.CancelAsync("never0123456789abcdef0123456789ab", "x", Ct));
        Assert.Equal("not_legal", (await Assert.ThrowsAsync<MoveRefusal>(() => s.Source.ExportAsync(MoveId, Ct))).Code);
    }

    [Fact]
    public async Task Cancel_WhileTheUploadRuns_StopsIt_DeletesThePackage_AndResumesTheTeam()
    {
        var s = await NewSource();
        s.Cloud.PutGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await Frozen(s);
        await s.Source.ExportAsync(MoveId, Ct);
        await s.Cloud.PutReached.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Single(Directory.GetFiles(s.StateDir, "*.package"));

        Assert.Equal("restored", await s.Source.CancelAsync(MoveId, "admin", Ct));
        await s.Source.WaitAsync(MoveId);
        Assert.Equal("restored", s.Source.StateOf(MoveId));
        Assert.False(await PausedAsync(s));
        Assert.Empty(Directory.GetFiles(s.StateDir, "*.package"));
        Assert.Null(s.Cloud.Told);
        Assert.DoesNotContain(s.Cloud.Progresses, p => p.State == "failed");
        Assert.Equal("restored", await s.Source.CancelAsync(MoveId, "admin", Ct));
    }

    [Fact]
    public async Task Cancel_AfterTheUpload_ResumesTheTeam()
    {
        var s = await NewSource();
        await Frozen(s);
        await s.Source.ExportAsync(MoveId, Ct);
        await s.Source.WaitAsync(MoveId);
        Assert.Equal("uploaded", s.Source.StateOf(MoveId));
        await s.Source.CancelAsync(MoveId, "verify failed", Ct);
        Assert.False(await PausedAsync(s));
        Assert.Equal("restored", s.Source.StateOf(MoveId));
    }

    [Fact]
    public async Task Cancel_OfATeamThatWasPausedBefore_LeavesItPaused()
    {
        var s = await NewSource();
        await s.Engine.PauseTeamAsync("Alpha", Ct);
        await Frozen(s);
        await s.Source.CancelAsync(MoveId, "person", Ct);
        Assert.True(await PausedAsync(s));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancel_Expired_AfterTheAppWasClosedForMoreThanTwoDays_PutsTheTeamBackAsItWas_AndDeletesThePackage(bool pausedBefore)
    {
        var s = await NewSource();
        if (pausedBefore) await s.Engine.PauseTeamAsync("Alpha", Ct);
        await Frozen(s);
        await s.Source.ExportAsync(MoveId, Ct);
        await s.Source.WaitAsync(MoveId);
        Assert.Equal("uploaded", s.Source.StateOf(MoveId));
        // A package a stopped process left behind (the upload deletes its own when it ends).
        File.WriteAllText(Path.Combine(s.StateDir, MoveId + ".package"), "left over");

        // The app was closed for 3 days: its files are that old, and a new process starts with no key in memory.
        foreach (var f in Directory.GetFiles(s.StateDir)) File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddDays(-3));
        var again = new TeamMoveSource(s.Engine, s.Cloud, s.StateDir);
        await again.RecoverAsync(_ => Task.FromResult(true), Ct);
        Assert.Single(s.Cloud.ToldAll);
        Assert.Equal("uploaded", again.StateOf(MoveId));

        Assert.Equal("restored", await again.CancelAsync(MoveId, "expired", Ct));

        Assert.Equal("restored", again.StateOf(MoveId));
        Assert.Equal(pausedBefore, await PausedAsync(s));
        Assert.Empty(Directory.GetFiles(s.StateDir, "*.package"));
    }

    [Fact]
    public async Task Link_AnswersEachStep_AndRefusesWhenTeamMovesIsOffOrTheStepIsNotLegal()
    {
        var s = await NewSource();
        var on = false;
        var audit = new List<string>();
        var link = new TeamMoveLink(s.Source, () => on, audit.Add);
        JsonObject Msg(string type, JsonObject? more = null)
        {
            var m = new JsonObject { ["type"] = type, ["id"] = "r1", ["moveId"] = MoveId };
            foreach (var kv in more ?? []) m[kv.Key] = kv.Value?.DeepClone();
            return m;
        }

        var off = await link.HandleAsync(Msg(TeamMoveLink.BeginType, new JsonObject { ["teamUid"] = s.Uid, ["targetName"] = "T" }), Ct);
        Assert.False(off["ok"]!.GetValue<bool>());
        Assert.Equal("not_allowed", off["reason"]!.GetValue<string>());
        Assert.Equal("teams.moveBegin.result", off["type"]!.GetValue<string>());
        Assert.Equal("r1", off["id"]!.GetValue<string>());
        Assert.False(await PausedAsync(s));

        on = true;
        var illegal = await link.HandleAsync(Msg(TeamMoveLink.ExportType), Ct);
        Assert.Equal("not_legal", illegal["reason"]!.GetValue<string>());
        var begun = await link.HandleAsync(Msg(TeamMoveLink.BeginType, new JsonObject { ["teamUid"] = s.Uid, ["targetName"] = "T" }), Ct);
        Assert.True(begun["ok"]!.GetValue<bool>());
        Assert.Contains(begun["state"]!.GetValue<string>(), new[] { "draining", "frozen" });
        Assert.Equal(begun["state"]!.GetValue<string>() == "frozen" ? "moving:frozen" : "moving:draining",
            (await link.HandleAsync(Msg(TeamMoveLink.StateType), Ct))["state"]!.GetValue<string>());
        var cancelled = await link.HandleAsync(Msg(TeamMoveLink.CancelType, new JsonObject { ["reason"] = "x" }), Ct);
        Assert.Equal("restored", cancelled["state"]!.GetValue<string>());
        Assert.Contains(audit, a => a.Contains("not_allowed"));
        Assert.DoesNotContain(audit, a => a.Contains(s.Uid));
    }

    private static JsonObject BeginWith(Setup s, string? targetSchema)
    {
        var begin = new JsonObject { ["type"] = "teams.moveBegin", ["id"] = "r1", ["moveId"] = MoveId, ["teamUid"] = s.Uid, ["targetName"] = "Birch" };
        if (targetSchema is null) return begin;
        // As it comes over the wire: the number is read from text.
        var text = begin.ToJsonString();
        return JsonNode.Parse(text[..^1] + ",\"targetSchema\":" + targetSchema + "}")!.AsObject();
    }

    /// <summary>"own-1", "own" and "own+1" are counted from this app's own newest migration; anything else is sent as it is.</summary>
    private static string Schema(string say) => say switch
    {
        "own-1" => $"{SchemaMigrator.Newest - 1}", "own" => $"{SchemaMigrator.Newest}", "own+1" => $"{SchemaMigrator.Newest + 1}", _ => say,
    };

    [Theory]
    [InlineData("own-1")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("-99999999999999999999999")]
    [InlineData("1000000.5")]
    [InlineData("1e9")]
    [InlineData("\"1000000\"")]
    [InlineData("true")]
    [InlineData("null")]
    [InlineData("{}")]
    public async Task Begin_ForAComputerWithAnOlderSchema_OrOneThatIsNoNumber_IsRefused_AndNothingIsPausedOrRecorded(string say)
    {
        var s = await NewSource();
        s.Source.ComputerName = "Maple";
        var audit = new List<string>();
        var link = new TeamMoveLink(s.Source, () => true, audit.Add);

        var answer = await link.HandleAsync(BeginWith(s, Schema(say)), Ct);

        Assert.Equal("""{"type":"teams.moveBegin.result","id":"r1","ok":false,"reason":"target_older_schema"}""", answer.ToJsonString());
        Assert.EndsWith("Birch has an older Yawble than Maple and cannot take the team. Update Yawble on Birch first. Nothing was paused and nothing was changed.", Assert.Single(audit));
        Assert.False(await PausedAsync(s));
        Assert.Equal("none", s.Source.StateOf(MoveId));
        Assert.Empty(s.Source.OpenMoveIds());
        Assert.False(Directory.Exists(s.StateDir));

        // Nothing is in the way of the same move once that computer is updated.
        Assert.True((await link.HandleAsync(BeginWith(s, Schema("own")), Ct))["ok"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData("own")]
    [InlineData("own+1")]
    [InlineData("9223372036854775807")]
    [InlineData("99999999999999999999999")]
    [InlineData(null)]
    public async Task Begin_ForAComputerWithTheSameOrANewerSchema_OrFromACloudThatSendsNone_GoesOn(string? say)
    {
        var s = await NewSource();
        var link = new TeamMoveLink(s.Source, () => true);

        var answer = await link.HandleAsync(BeginWith(s, say is null ? null : Schema(say)), Ct);

        Assert.True(answer["ok"]!.GetValue<bool>(), answer.ToJsonString());
        Assert.True(await PausedAsync(s));
        Assert.Equal([MoveId], s.Source.OpenMoveIds());
        // A move that has begun goes on, whatever a repeat says.
        Assert.True((await link.HandleAsync(BeginWith(s, "0"), Ct))["ok"]!.GetValue<bool>());
        Assert.True(await PausedAsync(s));
    }

    private static JsonObject PackageManifest(byte[] package)
    {
        using var zip = new ZipArchive(new MemoryStream(package));
        using var m = zip.GetEntry("manifest.json")!.Open();
        return (JsonObject)JsonNode.Parse(m)!;
    }

    private static List<string> PackageEntries(byte[] package)
    {
        using var zip = new ZipArchive(new MemoryStream(package));
        return [.. zip.Entries.Select(e => e.FullName)];
    }

    private async Task<byte[]> MoveThrough(Setup s, TeamMoveLink link, JsonObject begin)
    {
        begin["type"] = TeamMoveLink.BeginType;
        begin["id"] = "r1";
        begin["moveId"] = MoveId;
        begin["teamUid"] = s.Uid;
        begin["targetName"] = "Other PC";
        var answer = await link.HandleAsync(begin, Ct);
        Assert.True(answer["ok"]!.GetValue<bool>(), answer.ToJsonString());
        await Frozen(s);
        await s.Source.ExportAsync(MoveId, Ct);
        await s.Source.WaitAsync(MoveId);
        Assert.Equal("uploaded", s.Source.StateOf(MoveId));
        return Reassemble(s);
    }

    [Fact]
    public async Task Move_PassesTheProfileAndParts_ToTheExport()
    {
        var s = await NewSource();
        var home = Path.Combine(s.TeamRoot, "members", "Ada", "home");
        Directory.CreateDirectory(Path.Combine(home, "data"));
        File.WriteAllText(Path.Combine(home, "data", "big.bin"), "the big file");
        File.WriteAllText(Path.Combine(home, "todo.txt"), "todo");
        var link = new TeamMoveLink(s.Source, () => true);

        var package = await MoveThrough(s, link, new JsonObject
        {
            ["profile"] = "essentials",
            ["parts"] = new JsonArray(
                new JsonObject { ["key"] = "transcripts", ["days"] = 30 },
                new JsonObject { ["key"] = "homeFiles", ["files"] = new JsonArray("members/Ada/home/data/big.bin") }),
        });

        var manifest = PackageManifest(package);
        Assert.Equal("essentials", manifest["profile"]!.GetValue<string>());
        var parts = manifest["parts"]!.AsArray();
        Assert.Equal(["transcripts", "homeFiles"], parts.Select(p => p!["key"]!.GetValue<string>()));
        Assert.Equal(30, parts[0]!["days"]!.GetValue<int>());
        var entries = PackageEntries(package);
        Assert.Contains("files/team/members/Ada/home/data/big.bin", entries);
        Assert.DoesNotContain("files/team/members/Ada/home/todo.txt", entries);
        // The move's state file keeps the options, so an export after a restart carries the same.
        Assert.Equal(["transcripts", "homeFiles"], s.Source.OptionsOfMove(MoveId)!.Parts.Select(p => p.Key));
    }

    [Fact]
    public async Task Move_WithNoProfile_ExportsEssentials()
    {
        var s = await NewSource();
        var home = Path.Combine(s.TeamRoot, "members", "Ada", "home");
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, "todo.txt"), "todo");
        var link = new TeamMoveLink(s.Source, () => true);

        var package = await MoveThrough(s, link, []);

        var manifest = PackageManifest(package);
        Assert.Equal("essentials", manifest["profile"]!.GetValue<string>());
        Assert.Empty(manifest["parts"]!.AsArray());
        Assert.DoesNotContain(PackageEntries(package), e => e.StartsWith("files/team/members/", StringComparison.Ordinal));
        var recorded = s.Source.OptionsOfMove(MoveId)!;
        Assert.Equal(("essentials", 0), (recorded.Profile, recorded.Parts.Count));
    }

    public static TheoryData<string, string> BadMoveOptions => new()
    {
        { "bad_profile", """{"profile":"everything"}""" },
        { "bad_parts", """{"parts":[{"key":"secrets"}]}""" },
        { "bad_parts", """{"parts":[{"key":"logs","days":0}]}""" },
        { "bad_parts", """{"parts":{"key":"logs"}}""" },
        { "bad_parts", """{"parts":[{"key":"homeFiles","files":["documents/notes.md"]}]}""" },
        { "bad_parts", """{"parts":[{"key":"homeFiles","files":["members/Ada/home/missing.bin"]}]}""" },
        { "bad_parts", """{"parts":[{"key":"homeFiles","files":["members/Ada/home/yt/scratch.bin"]}]}""" },
    };

    [Theory]
    [MemberData(nameof(BadMoveOptions))]
    public async Task Move_WithABadProfileOrPart_IsRefused_AndTheTeamIsNotPaused(string code, string options)
    {
        var s = await NewSource();
        var temp = Path.Combine(s.TeamRoot, "members", "Ada", "home", "yt");
        Directory.CreateDirectory(temp);
        File.WriteAllText(Path.Combine(temp, "scratch.bin"), "temp");
        var link = new TeamMoveLink(s.Source, () => true);
        var begin = (JsonObject)JsonNode.Parse(options)!;
        begin["type"] = TeamMoveLink.BeginType;
        begin["id"] = "r1";
        begin["moveId"] = MoveId;
        begin["teamUid"] = s.Uid;
        begin["targetName"] = "Other PC";

        var answer = await link.HandleAsync(begin, Ct);

        Assert.False(answer["ok"]!.GetValue<bool>());
        Assert.Equal(code, answer["reason"]!.GetValue<string>());
        Assert.False(await PausedAsync(s));
        Assert.Equal("none", s.Source.StateOf(MoveId));
    }

    [Fact]
    public void Hello_ListsTeamMovesOnlyWhenOffered_AndTheAllowanceIsOffUntilTheOwnerTurnsItOn()
    {
        static List<string> Caps(JsonObject h) => h["caps"]!.AsArray().Select(c => c!.GetValue<string>()).ToList();
        Assert.DoesNotContain("teamMoves", Caps(CloudLink.Hello()));
        Assert.Contains("teamMoves", Caps(CloudLink.Hello(teamMoves: true)));

        var settings = new LinkSettings("https://site.test/", "i", "s", null, null, null);
        Assert.False(settings.AllowTeamMoves);
        Assert.False(settings.AllowsJson()["teamMoves"]!.GetValue<bool>());
        Assert.True(settings.AllowYawbleAgent);
        var on = settings.Apply(new JsonObject { ["teamMoves"] = true });
        Assert.True(on.AllowTeamMoves);
        Assert.True(on.AllowsJson()["teamMoves"]!.GetValue<bool>());
        Assert.True(on.Apply(new JsonObject { ["yawbleAgent"] = false }).AllowTeamMoves);
        Assert.True(on.Apply(new JsonObject { ["teamMoves"] = "yes" }).AllowTeamMoves);
        Assert.False(on.Apply(new JsonObject { ["teamMoves"] = false }).AllowTeamMoves);
    }

    [Theory]
    // before: Team moves, confirmed words; the change; after: Team moves, confirmed words
    [InlineData(true, 0, """{"teamMovesLinks":true}""", true, 1)]
    [InlineData(false, 0, """{"teamMoves":true,"teamMovesLinks":true}""", true, 1)]
    [InlineData(false, 0, """{"teamMoves":true}""", true, 0)] // an older window: it did not show the words
    [InlineData(false, 0, """{"teamMovesLinks":true}""", false, 0)]
    [InlineData(true, 1, """{"teamMoves":false}""", false, 0)]
    [InlineData(true, 1, """{"teamMoves":false,"teamMovesLinks":true}""", false, 0)]
    [InlineData(true, 1, """{"teamMovesLinks":false}""", true, 0)]
    [InlineData(true, 1, """{"yawbleAgent":false}""", true, 1)]
    [InlineData(true, 1, """{"teamMoves":true}""", true, 1)]
    [InlineData(true, 0, """{"teamMovesLinks":"true"}""", true, 0)]
    [InlineData(true, 0, """{"teamMovesLinks":1}""", true, 0)]
    [InlineData(false, 1, """{"teamMoves":true}""", true, 0)] // a file someone edited: words without the switch count for nothing
    public void TheWordsOfTheSwitch_AreConfirmedOnlyByAWindowThatNamesThem_AndForgottenWhenItIsTurnedOff(bool moves, int words, string change, bool movesAfter, int wordsAfter)
    {
        var after = new LinkSettings("https://site.test/", "i", "s", null, null, null, AllowTeamMoves: moves, TeamMovesWords: words)
            .Apply(JsonNode.Parse(change)!.AsObject());
        Assert.Equal((movesAfter, wordsAfter), (after.AllowTeamMoves, after.TeamMovesWords));
        Assert.Equal(movesAfter && wordsAfter == 1, after.AllowsJson()["teamMovesLinks"]!.GetValue<bool>());
    }

    /// <summary>What a hello says about team moves: its two capabilities and the field.</summary>
    private static string OfMoves(JsonObject hello)
    {
        var caps = hello["caps"]!.AsArray().Select(c => c!.GetValue<string>()).ToList();
        return $"{(caps.Contains("teamMoves") ? "on" : "off")}, {(caps.Contains("teamMovesLinks") ? "cap" : "no cap")}, {hello["teamMovesLinks"]?.GetValue<string>() ?? "no field"}";
    }

    [Theory]
    [InlineData(false, false, "off, no cap, no field")]
    [InlineData(false, true, "off, no cap, no field")]
    [InlineData(true, false, "on, no cap, unconfirmed")]
    [InlineData(true, true, "on, cap, confirmed")]
    public void TheHello_SaysWhetherAMoveMayCreate_OnlyWhileTeamMovesIsOn(bool moves, bool links, string expected) =>
        Assert.Equal(expected, OfMoves(CloudLink.Hello(teamMoves: moves, teamMovesLinks: links)));

    /// <summary>A connected link on settings from an older version: Team moves off.</summary>
    private async Task<(CloudLink Link, Yawble.Core.Tests.Link.SiteSocket Site)> Linked(bool withMoves = true, bool on = false, Func<JsonObject, Task>? onTheWay = null)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_dir, "link-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        await File.WriteAllTextAsync(Path.Combine(dir, "cloud-link.json"),
            $$"""{"url":"https://site.test/","instanceId":"i1","secret":"s","instanceName":"Desk","allowTeamMoves":{{(on ? "true" : "false")}}}""", Ct);
        var site = new Yawble.Core.Tests.Link.SiteSocket { OnTheWay = onTheWay };
        var link = new CloudLink(dir, (_, _, _) => Task.FromResult<JsonNode?>(null), new Yawble.Core.Ui.AppEvents())
        {
            OpenSocket = (_, _) => Task.FromResult<System.Net.WebSockets.WebSocket>(site),
            Wait = (_, ct) => Task.Delay(Timeout.Infinite, ct),
        };
        if (withMoves) link.TeamMoves = new TeamMoveLink((await NewSource()).Source, () => link.AllowsTeamMoves, null, null, () => link.AllowsTeamMovesLinks);
        link.Start();
        return (link, site);
    }

    [Fact]
    public async Task EachChangeOfTheSwitchOrItsConfirmation_ReachesTheCloud_OnTheOpenConnection()
    {
        var (link, site) = await Linked();
        await using var _ = link;
        async Task<string> Next() => OfMoves(await site.NextAsync("hello"));
        Assert.Equal("off, no cap, no field", await Next());

        link.SetAllows(new JsonObject { ["teamMoves"] = true });
        Assert.Equal("on, no cap, unconfirmed", await Next());
        link.SetAllows(new JsonObject { ["teamMovesLinks"] = true });
        Assert.Equal("on, cap, confirmed", await Next());
        link.SetAllows(new JsonObject { ["teamMovesLinks"] = true });   // no change: no hello, so the next one is of the change after it
        link.SetAllows(new JsonObject { ["teamMovesLinks"] = false });
        Assert.Equal("on, no cap, unconfirmed", await Next());
        link.SetAllows(new JsonObject { ["teamMoves"] = true, ["teamMovesLinks"] = true });
        Assert.Equal("on, cap, confirmed", await Next());
        link.SetAllows(new JsonObject { ["teamMoves"] = false });
        Assert.Equal("off, no cap, no field", await Next());
        link.SetAllows(new JsonObject { ["teamMoves"] = true });   // on again: the words are to be confirmed again
        Assert.Equal("on, no cap, unconfirmed", await Next());
    }

    [Fact]
    public async Task AChangeWhileTheFirstHelloIsOnItsWay_IsToldAfterIt()
    {
        var going = new TaskCompletionSource();
        var arrive = new TaskCompletionSource();
        var (link, site) = await Linked(on: true, onTheWay: m =>
        {
            if ((string?)m["type"] != "hello") return Task.CompletedTask;
            going.TrySetResult();
            return arrive.Task;
        });
        await using var _ = link;
        await going.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        link.SetAllows(new JsonObject { ["teamMovesLinks"] = true });
        arrive.SetResult();
        Assert.Equal("on, no cap, unconfirmed", OfMoves(await site.NextAsync("hello")));
        Assert.Equal("on, cap, confirmed", OfMoves(await site.NextAsync("hello")));
    }

    [Fact]
    public async Task AComputerThatTakesNoMoves_OffersNone_WhateverTheSwitchSays()
    {
        var (link, site) = await Linked(withMoves: false, on: true);
        await using var _ = link;
        Assert.Equal("off, no cap, no field", OfMoves(await site.NextAsync("hello")));
    }

    [Fact]
    public async Task Link_OnConnect_AsksTheCloud_AndLeavesAMoveItStillKnowsAlone()
    {
        var s = await NewSource();
        var link = new TeamMoveLink(s.Source, () => true) { AskWait = TimeSpan.FromMilliseconds(200) };
        var sent = new List<JsonObject>();
        await link.ConnectedAsync(m => { sent.Add(m); return Task.CompletedTask; }, Ct);
        Assert.Equal("move.ask", sent.Single()["type"]!.GetValue<string>());
        Assert.Empty(sent.Single()["moveIds"]!.AsArray());

        await Frozen(s);
        sent.Clear();
        await link.ConnectedAsync(m =>
        {
            sent.Add(m);
            link.HandleAskResult(new JsonObject { ["type"] = "move.ask.result", ["moveIds"] = new JsonArray(MoveId) });
            return Task.CompletedTask;
        }, Ct);
        Assert.Equal(MoveId, sent.Single()["moveIds"]![0]!.GetValue<string>());
        Assert.Equal("moving:frozen", s.Source.StateOf(MoveId));

        var off = new TeamMoveLink(s.Source, () => false);
        sent.Clear();
        await off.ConnectedAsync(m => { sent.Add(m); return Task.CompletedTask; }, Ct);
        Assert.Empty(sent);
        Assert.True(TeamMoveLink.IsSiteMessage("teams.moveExport"));
        Assert.True(TeamMoveLink.IsSiteMessage("move.ask.result"));
        Assert.False(TeamMoveLink.IsSiteMessage("call"));
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string? Auth)> Seen { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Seen.Add((request.Method, request.RequestUri!.AbsolutePath, request.Headers.Authorization?.ToString()));
            return Task.FromResult(answer(request));
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string json) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task HttpCloud_UsesTheContractPaths_AndMapsItsRefusals()
    {
        var handler = new FakeHandler(r => r.RequestUri!.AbsolutePath switch
        {
            var p when p.EndsWith("/transfer") => Json(HttpStatusCode.OK, "{\"missing\":[2,3]}"),
            var p when p.EndsWith("/parts/1") => Json(HttpStatusCode.Conflict, "{\"error\":\"sealed\",\"message\":\"already sealed\"}"),
            var p when p.EndsWith("/seal") => Json(HttpStatusCode.Conflict, "{\"error\":\"incomplete\",\"missing\":[2]}"),
            _ => Json(HttpStatusCode.OK, "{}"),
        });
        var sent = new List<JsonObject>();
        var cloud = new HttpTeamMoveCloud(new HttpClient(handler), () => (new Uri("https://site.test/"), "inst.secret"), sent.Add);

        Assert.Equal([2, 3], await cloud.BeginTransferAsync(MoveId, 100, 3, Ct));
        await cloud.PutPartAsync(MoveId, 2, [1, 2, 3], Ct);
        var sealedErr = await Assert.ThrowsAsync<MoveRefusal>(() => cloud.PutPartAsync(MoveId, 1, [1], Ct));
        Assert.Equal("sealed", sealedErr.Code);
        Assert.Equal([2], await cloud.SealAsync(MoveId, Ct));
        Assert.Equal((HttpMethod.Put, $"/api/link/moves/{MoveId}/parts/2", "Bearer inst.secret"), handler.Seen[1]);
        Assert.Equal((HttpMethod.Post, $"/api/link/moves/{MoveId}/transfer", "Bearer inst.secret"), handler.Seen[0]);

        cloud.Progress(MoveId, "uploading", 5, 10, "part 1 of 2");
        Assert.Equal("move.progress", sent[0]["type"]!.GetValue<string>());
        Assert.Equal(5, sent[0]["done"]!.GetValue<long>());
    }

    [Fact]
    public async Task HttpCloud_TooLarge_IsRefusedWithItsMeasuredSize_AndOfflineWithoutALink()
    {
        var big = new FakeHandler(_ => Json(HttpStatusCode.RequestEntityTooLarge, "{\"error\":\"too_large\",\"message\":\"the team is 25 GiB\"}"));
        var cloud = new HttpTeamMoveCloud(new HttpClient(big), () => (new Uri("https://site.test/"), "i.s"), _ => { });
        var e = await Assert.ThrowsAsync<MoveRefusal>(() => cloud.BeginTransferAsync(MoveId, 1, 1, Ct));
        Assert.Equal("too_large", e.Code);
        Assert.Contains("25 GiB", e.Message);

        var none = new HttpTeamMoveCloud(new HttpClient(big), () => null, _ => { });
        Assert.Equal("offline", (await Assert.ThrowsAsync<MoveRefusal>(() => none.SealAsync(MoveId, Ct))).Code);
    }

    [Fact]
    public void Parts_SizesAddUp_ForEdgeLengths()
    {
        foreach (var plain in new long[] { 0, 1, TeamMoveParts.PartSize - 1, TeamMoveParts.PartSize, TeamMoveParts.PartSize + 1, 3L * TeamMoveParts.PartSize })
        {
            var parts = TeamMoveParts.PartCount(plain);
            Assert.Equal(TeamMoveParts.StoredBytes(plain), Enumerable.Range(1, parts).Sum(n => (long)TeamMoveParts.StoredSize(plain, n)));
        }
        Assert.Equal(1, TeamMoveParts.PartCount(0));
        Assert.Equal(2, TeamMoveParts.PartCount(TeamMoveParts.PartSize + 1));
    }
}
