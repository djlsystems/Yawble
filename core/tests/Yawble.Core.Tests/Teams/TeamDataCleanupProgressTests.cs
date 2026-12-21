using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Sandboxing;
using Yawble.Core.Storage;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Policy;
using Yawble.Core.Ui.Routes;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>teams.dataCleanupStatus: the clean-ups going now, and the refusal of a second one for the same member.</summary>
public sealed class TeamDataCleanupProgressTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-cleanprog-").FullName;
    private readonly List<IDisposable> _owned = [];

    public void Dispose()
    {
        foreach (var d in _owned) d.Dispose();
        try { TestFiles.DeleteTree(_dir); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static void Put(string path, int bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, new string('x', bytes));
    }

    /// <summary>The real files, except that removing a path containing <see cref="Hold"/> waits to be let go (or fails when <see cref="Fail"/>).</summary>
    private sealed class HoldingFiles : IProfileFiles
    {
        private readonly DiskProfileFiles _inner = new();
        public string? Hold;
        public bool Fail;
        public readonly SemaphoreSlim Held = new(0);
        public readonly ManualResetEventSlim Release = new(false);

        public IReadOnlyList<ProfileEntry> Children(string folder) => _inner.Children(folder);
        public long Size(ProfileEntry entry) => _inner.Size(entry);

        public void Delete(ProfileEntry entry)
        {
            if (Hold is not null && entry.Path.Contains(Hold, StringComparison.Ordinal))
            {
                Held.Release();
                Assert.True(Release.Wait(TimeSpan.FromSeconds(30)));
                if (Fail) throw new InvalidOperationException("the disk went away");
            }
            _inner.Delete(entry);
        }
    }

    private sealed record Rig(BusEngine Engine, TempDb Db, string Root, HoldingFiles Files);

    private async Task<Rig> NewComputer()
    {
        var root = Path.Combine(_dir, "app");
        Directory.CreateDirectory(root);
        var db = new TempDb();
        var files = new HoldingFiles();
        var engine = new BusEngine(new BusStore(db.ConnectionString) { AppDataRoot = root }, new ScriptedRunner(),
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false })
        {
            ProfileCleanup = new RunProfileCleanup(files, TimeProvider.System, (_, _) => false, new MemberRunFlags(), null, _ => { }),
        };
        await engine.StartAsync(Ct);
        _owned.Add(db);
        _owned.Add(new Disposer(() => { files.Release.Set(); engine.DisposeAsync().AsTask().GetAwaiter().GetResult(); }));
        return new Rig(engine, db, root, files);
    }

    private sealed class Disposer(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    private static string TeamRoot(Rig rig, long id)
    {
        using var c = Db.Open(rig.Db.ConnectionString);
        return Path.Combine(rig.Root, "teams", c.ScalarString("SELECT folder FROM teams WHERE id = $id;", ("$id", id))!);
    }

    private static string Yt(string teamRoot, string member) => Path.Combine(teamRoot, "members", member, "home", "yt");

    [Fact]
    public async Task TheStatus_ShowsTheRunningCleanup_WithWhatItRemovedSoFar_AndIsEmptyOnceItEnds()
    {
        var rig = await NewComputer();
        var id = await rig.Engine.CreateTeamAsync("Alpha", ct: Ct);
        await rig.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        var root = TeamRoot(rig, id);
        Put(Path.Combine(Yt(root, "Ada"), "a-first", "f"), 12);
        Put(Path.Combine(Yt(root, "Ada"), "z-second", "f"), 5);
        rig.Files.Hold = "z-second";
        Assert.Empty(rig.Engine.DataCleanupStatus(id));

        var before = DateTimeOffset.UtcNow;
        var cleanup = Task.Run(() => rig.Engine.DataCleanupAsync(id, "ada", ["temp", "profiles"], Ct), Ct);
        Assert.True(await rig.Files.Held.WaitAsync(TimeSpan.FromSeconds(30), Ct));

        var running = Assert.Single(rig.Engine.DataCleanupStatus(id));
        Assert.Equal("Ada", running.Member);
        Assert.Equal(["temp", "profiles"], running.Kinds);
        Assert.InRange(running.StartedAt, before - TimeSpan.FromSeconds(1), DateTimeOffset.UtcNow);
        Assert.Equal((1, 12L), (running.RemovedEntries, running.RemovedBytes));
        Assert.Empty(rig.Engine.DataCleanupStatus(id + 1));

        rig.Files.Release.Set();
        var done = await cleanup;
        Assert.Equal((2, 17L), (done.RemovedEntries, done.RemovedBytes));
        Assert.Empty(rig.Engine.DataCleanupStatus(id));
    }

    [Fact]
    public async Task TheStatus_IsEmptyAfterACleanupThatThrows_AndANewOneIsAccepted()
    {
        var rig = await NewComputer();
        var id = await rig.Engine.CreateTeamAsync("Alpha", ct: Ct);
        await rig.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        Put(Path.Combine(Yt(TeamRoot(rig, id), "Ada"), "x", "f"), 3);
        rig.Files.Hold = "x";
        rig.Files.Fail = true;
        rig.Files.Release.Set();

        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Engine.DataCleanupAsync(id, "Ada", ["temp"], Ct));

        Assert.Empty(rig.Engine.DataCleanupStatus(id));
        rig.Files.Hold = null;
        var again = await rig.Engine.DataCleanupAsync(id, "Ada", ["temp"], Ct);
        Assert.Equal(1, again.RemovedEntries);
    }

    [Fact]
    public async Task TwoMembersCleanAtTheSameTime_AndTheSameMemberIsRefused_InAnyLetterCase()
    {
        var rig = await NewComputer();
        var id = await rig.Engine.CreateTeamAsync("Alpha", ct: Ct);
        await rig.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        await rig.Engine.AddMemberAsync("Alpha", "Bea", ct: Ct);
        var root = TeamRoot(rig, id);
        Put(Path.Combine(Yt(root, "Ada"), "hold", "f"), 3);
        Put(Path.Combine(Yt(root, "Bea"), "x", "f"), 4);
        Put(Path.Combine(root, "members", "Old", "a"), 2);
        rig.Files.Hold = "hold";

        var adas = Task.Run(() => rig.Engine.DataCleanupAsync(id, "Ada", ["temp"], Ct), Ct);
        Assert.True(await rig.Files.Held.WaitAsync(TimeSpan.FromSeconds(30), Ct));

        var bea = await rig.Engine.DataCleanupAsync(id, "Bea", ["temp"], Ct);
        Assert.Equal((1, 4L), (bea.RemovedEntries, bea.RemovedBytes));
        Assert.Equal(["Ada"], rig.Engine.DataCleanupStatus(id).Select(r => r.Member));

        var refusal = await Assert.ThrowsAsync<BusRefusal>(() => rig.Engine.DataCleanupAsync(id, "aDA", ["worktrees"], Ct));
        Assert.Equal(("cleanup_running", "a clean-up of Ada is already running"), (refusal.Code, refusal.Message));

        rig.Files.Release.Set();
        await adas;
        Assert.Empty(rig.Engine.DataCleanupStatus(id));
        rig.Files.Hold = null;

        // Removing a deleted member's folder is the same kind of clean-up: a second one of the same name is refused.
        rig.Files.Release.Reset();
        rig.Files.Hold = Path.Combine("members", "Old");
        var removal = Task.Run(() => rig.Engine.DataRemoveMemberFolderAsync(id, "Old", Ct), Ct);
        Assert.True(await rig.Files.Held.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        var folder = Assert.Single(rig.Engine.DataCleanupStatus(id));
        Assert.Equal("Old", folder.Member);
        Assert.Equal(["folder"], folder.Kinds);
        var again = await Assert.ThrowsAsync<BusRefusal>(() => rig.Engine.DataRemoveMemberFolderAsync(id, "old", Ct));
        Assert.Equal(("cleanup_running", "a clean-up of Old is already running"), (again.Code, again.Message));
        rig.Files.Release.Set();
        await removal;
        Assert.Empty(rig.Engine.DataCleanupStatus(id));
    }

    [Fact]
    public void TheStatusJson_HasTheContractsFieldNames()
    {
        var started = new DateTimeOffset(2026, 12, 21, 20, 30, 15, 120, TimeSpan.Zero);
        var json = TeamRoutes.CleanupStatusJson([new CleanupProgress("Ada", ["temp", "folder"], started, 3, 4096)]);

        Assert.Equal(["running"], json.Select(p => p.Key));
        var row = json["running"]!.AsArray().Single()!.AsObject();
        Assert.Equal(["member", "kinds", "startedAt", "removedEntries", "removedBytes"], row.Select(p => p.Key));
        Assert.Equal("Ada", row["member"]!.GetValue<string>());
        Assert.Equal(["temp", "folder"], row["kinds"]!.AsArray().Select(k => k!.GetValue<string>()));
        Assert.Equal("2026-12-21T20:30:15.120Z", row["startedAt"]!.GetValue<string>());
        Assert.Equal(3, row["removedEntries"]!.GetValue<int>());
        Assert.Equal(4096L, row["removedBytes"]!.GetValue<long>());
        Assert.Equal("[]", TeamRoutes.CleanupStatusJson([])["running"]!.ToJsonString());
    }

    [Fact]
    public void TheCleanupJson_KeepsTheSkippedShape()
    {
        var json = TeamRoutes.CleanupJson(new MemberCleanup(10, 2, [new CleanupSkip("a/b", RunProfileCleanup.ReasonDenied)]));

        Assert.Equal(["removedBytes", "removedEntries", "skipped"], json.Select(p => p.Key));
        var skip = json["skipped"]!.AsArray().Single()!.AsObject();
        Assert.Equal(["path", "reason"], skip.Select(p => p.Key));
        Assert.Equal("access denied", skip["reason"]!.GetValue<string>());
    }
}
