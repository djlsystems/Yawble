using Yawble.Core.Bus;
using Yawble.Core.Sandboxing;
using Yawble.Core.Storage;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Policy;
using Yawble.Core.Ui.Routes;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>teams.dataRemoveHomeEntry, and teams.dataCleanup for a member who was deleted while its folder is still here.</summary>
public sealed class HomeEntryRemovalTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-homeentry-").FullName;
    private readonly List<IDisposable> _owned = [];

    public void Dispose()
    {
        foreach (var d in _owned) d.Dispose();
        try { TestFiles.DeleteTree(_dir); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static string Put(string path, int bytes, bool readOnly = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, new string('x', bytes));
        if (readOnly) File.SetAttributes(path, FileAttributes.ReadOnly);
        return path;
    }

    /// <summary>The real files, except that a path containing <see cref="Hold"/> waits to be let go, and one containing <see cref="Lock"/> is in use.</summary>
    private sealed class TestFiles2 : IProfileFiles
    {
        private readonly DiskProfileFiles _inner = new();
        public string? Hold, Lock;
        public Action<string>? OnDelete;
        public readonly SemaphoreSlim Held = new(0);
        public readonly ManualResetEventSlim Release = new(false);

        public IReadOnlyList<ProfileEntry> Children(string folder) => _inner.Children(folder);
        public long Size(ProfileEntry entry) => _inner.Size(entry);

        public void Delete(ProfileEntry entry)
        {
            OnDelete?.Invoke(entry.Path);
            if (Hold is not null && entry.Path.Contains(Hold, StringComparison.Ordinal))
            {
                Held.Release();
                Assert.True(Release.Wait(TimeSpan.FromSeconds(30)));
            }
            if (Lock is not null && entry.Path.Contains(Lock, StringComparison.Ordinal)) throw new IOException("in use");
            _inner.Delete(entry);
        }
    }

    private sealed record Rig(BusEngine Engine, TempDb Db, string Root, TestFiles2 Files, MemberRunFlags Flags, HashSet<string> Registry, long Id, string TeamRoot);

    private sealed class Disposer(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    private async Task<Rig> NewComputer()
    {
        var root = Path.Combine(_dir, "app");
        Directory.CreateDirectory(root);
        var db = new TempDb();
        var files = new TestFiles2();
        var flags = new MemberRunFlags();
        var registry = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var engine = new BusEngine(new BusStore(db.ConnectionString) { AppDataRoot = root }, new ScriptedRunner(),
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false })
        {
            ProfileCleanup = new RunProfileCleanup(files, TimeProvider.System, (t, m) => registry.Contains(t + "/" + m), flags, null, _ => { }),
        };
        await engine.StartAsync(Ct);
        var id = await engine.CreateTeamAsync("Alpha", ct: Ct);
        await engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        _owned.Add(db);
        _owned.Add(new Disposer(() => { files.Release.Set(); engine.DisposeAsync().AsTask().GetAwaiter().GetResult(); }));
        string teamRoot;
        using (var c = Db.Open(db.ConnectionString))
            teamRoot = Path.Combine(root, "teams", c.ScalarString("SELECT folder FROM teams WHERE id = $id;", ("$id", id))!);
        return new Rig(engine, db, root, files, flags, registry, id, teamRoot);
    }

    private static string Home(Rig rig, string member) => Path.Combine(rig.TeamRoot, "members", member, "home");

    private static string PathOf(string member, string entry) => $"members/{member}/home/{entry}";

    private static async Task<string> CodeOf(Func<Task> call) => (await Assert.ThrowsAsync<BusRefusal>(call)).Code;

    private static void Link(string link, string target)
    {
        try { Directory.CreateSymbolicLink(link, target); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Assert.Skip("cannot make a symlink here"); }
    }

    [Fact]
    public async Task ARemoval_TakesOneEntryOfACurrentMembersHome_AndNothingElse()
    {
        var rig = await NewComputer();
        Put(Path.Combine(Home(rig, "Ada"), "big", "a", "f"), 30);
        Put(Path.Combine(Home(rig, "Ada"), "big", "g"), 12);
        Put(Path.Combine(Home(rig, "Ada"), "keep", "f"), 5);
        Put(Path.Combine(Home(rig, "Ada"), ".claude", "settings.json"), 2);
        Put(Path.Combine(rig.TeamRoot, "members", "Ada", "repo", "r"), 3);

        var result = await rig.Engine.DataRemoveHomeEntryAsync(rig.Id, "ada", PathOf("Ada", "big"), Ct);

        Assert.Equal(42L, result.RemovedBytes);
        Assert.Equal(4, result.RemovedEntries);
        Assert.Empty(result.Skipped);
        Assert.False(Directory.Exists(Path.Combine(Home(rig, "Ada"), "big")));
        Assert.True(File.Exists(Path.Combine(Home(rig, "Ada"), "keep", "f")));
        Assert.True(File.Exists(Path.Combine(Home(rig, "Ada"), ".claude", "settings.json")));
        Assert.True(File.Exists(Path.Combine(rig.TeamRoot, "members", "Ada", "repo", "r")));
        Assert.Equal(["removedBytes", "removedEntries", "skipped"], TeamRoutes.CleanupJson(result).Select(p => p.Key));
    }

    [Fact]
    public async Task ARemoval_TakesOneFile_AndWorksForADeletedMember()
    {
        var rig = await NewComputer();
        Put(Path.Combine(Home(rig, "Old"), "dump.bin"), 9);
        Put(Path.Combine(Home(rig, "Old"), "other"), 4);

        var result = await rig.Engine.DataRemoveHomeEntryAsync(rig.Id, "Old", PathOf("Old", "dump.bin"), Ct);

        Assert.Equal((9L, 1), (result.RemovedBytes, result.RemovedEntries));
        Assert.False(File.Exists(Path.Combine(Home(rig, "Old"), "dump.bin")));
        Assert.True(File.Exists(Path.Combine(Home(rig, "Old"), "other")));
    }

    [Fact]
    public async Task ARemoval_TakesReadOnlyFiles()
    {
        var rig = await NewComputer();
        Put(Path.Combine(Home(rig, "Ada"), "r", ".git", "objects", "ab", "cd"), 10, readOnly: true);
        Put(Path.Combine(Home(rig, "Ada"), "r", "ro.txt"), 5, readOnly: true);

        var result = await rig.Engine.DataRemoveHomeEntryAsync(rig.Id, "Ada", PathOf("Ada", "r"), Ct);

        Assert.Empty(result.Skipped);
        Assert.Equal(15L, result.RemovedBytes);
        Assert.False(Directory.Exists(Path.Combine(Home(rig, "Ada"), "r")));
    }

    [Theory]
    [InlineData(".claude")]
    [InlineData(".CLAUDE")]
    [InlineData(".Codex")]
    [InlineData(".grok")]
    [InlineData(".GEMINI")]
    [InlineData(".yawble")]
    [InlineData(".claude.json")]
    [InlineData(".CLAUDE.JSON")]
    [InlineData(".codex.bak")]
    [InlineData("AppData")]
    [InlineData("appdata")]
    [InlineData(".config")]
    [InlineData(".ssh")]
    [InlineData(".aws")]
    [InlineData(".netrc")]
    [InlineData("auth.json")]
    [InlineData("my-token.txt")]
    [InlineData("deploy.pem")]
    public async Task ASignInOrStateEntry_IsRefused_InAnyLetterCase_AndStaysWhereItIs(string entry)
    {
        var rig = await NewComputer();
        var file = Put(Path.Combine(Home(rig, "Ada"), entry), 3);

        Assert.Equal("protected_entry", await CodeOf(() => rig.Engine.DataRemoveHomeEntryAsync(rig.Id, "Ada", PathOf("Ada", entry), Ct)));
        Assert.Equal("protected_entry", await CodeOf(() => rig.Engine.DataRemoveHomeEntryAsync(rig.Id, "Ada", PathOf("Ada", entry.ToUpperInvariant()), Ct)));

        Assert.True(File.Exists(file));
        Assert.Empty(rig.Engine.DataCleanupStatus(rig.Id));
    }

    [Fact]
    public async Task AFolderThatHoldsASignIn_IsRefused_AlsoForADeletedMember()
    {
        var rig = await NewComputer();
        var claude = Put(Path.Combine(Home(rig, "Old"), ".claude", ".credentials.json"), 3);
        var gh = Put(Path.Combine(Home(rig, "Old"), "AppData", "Roaming", "GitHub CLI", "hosts.yml"), 3);

        Assert.Equal("protected_entry", await CodeOf(() => rig.Engine.DataRemoveHomeEntryAsync(rig.Id, "Old", PathOf("Old", ".claude"), Ct)));
        Assert.Equal("protected_entry", await CodeOf(() => rig.Engine.DataRemoveHomeEntryAsync(rig.Id, "Old", PathOf("Old", "AppData"), Ct)));

        Assert.True(File.Exists(claude));
        Assert.True(File.Exists(gh));
    }

    [Theory]
    [InlineData("")]
    [InlineData("members/Ada/home")]
    [InlineData("members/Ada/home/")]
    [InlineData("members/Ada/home/a/b")]
    [InlineData("members/Ada/home/.")]
    [InlineData("members/Ada/home/..")]
    [InlineData("members/Ada/home/../x")]
    [InlineData("members/Ada/home/big/..")]
    [InlineData("members/Ada/../Bea/home/big")]
    [InlineData("members/Bea/home/big")]
    [InlineData("members/Ada/home\\big")]
    [InlineData("members\\Ada\\home\\big")]
    [InlineData("members/Ada/home/big:stream")]
    [InlineData("C:/members/Ada/home/big")]
    [InlineData("/members/Ada/home/big")]
    [InlineData("big")]
    [InlineData("home/big")]
    [InlineData("members/Ada/home/big.")]
    [InlineData("members/Ada/home/big ")]
    [InlineData("members/Ada/home//big")]
    [InlineData("members/Ada/repo/big")]
    [InlineData("members/Ada/x/home/big")]
    [InlineData("teams/members/Ada/home/big")]
    public async Task APathThatIsNotOneEntryDirectlyInTheMembersHome_IsRefused_AndNothingIsRemoved(string path)
    {
        var rig = await NewComputer();
        await rig.Engine.AddMemberAsync("Alpha", "Bea", ct: Ct);
        var big = Put(Path.Combine(Home(rig, "Ada"), "big", "f"), 3);
        var other = Put(Path.Combine(Home(rig, "Bea"), "big", "f"), 3);
        var repo = Put(Path.Combine(rig.TeamRoot, "members", "Ada", "repo", "big"), 3);
        var outside = Put(Path.Combine(rig.TeamRoot, "x", "keep"), 3);

        Assert.Equal("bad_path", await CodeOf(() => rig.Engine.DataRemoveHomeEntryAsync(rig.Id, "Ada", path, Ct)));

        Assert.All([big, other, repo, outside], f => Assert.True(File.Exists(f)));
    }

    [Fact]
    public async Task AMissingEntry_IsRefused_NoSuchEntry_AndAMemberWithNeitherARowNorAFolder_NoSuchMember()
    {
        var rig = await NewComputer();
        Directory.CreateDirectory(Home(rig, "Ada"));

        Assert.Equal("no_such_entry", await CodeOf(() => rig.Engine.DataRemoveHomeEntryAsync(rig.Id, "Ada", PathOf("Ada", "nothing"), Ct)));
        Assert.Equal("no_such_member", await CodeOf(() => rig.Engine.DataRemoveHomeEntryAsync(rig.Id, "Nobody", PathOf("Nobody", "x"), Ct)));
        Assert.Equal("no_such_member", await CodeOf(() => rig.Engine.DataCleanupAsync(rig.Id, "Nobody", ["temp"], Ct)));
    }

    [Fact]
    public async Task ALinkAsTheEntry_IsRefusedAsBadPath_AndItsTargetIsUntouched()
    {
        var rig = await NewComputer();
        var target = Put(Path.Combine(_dir, "outside", "precious"), 4);
        Directory.CreateDirectory(Home(rig, "Ada"));
        Link(Path.Combine(Home(rig, "Ada"), "linked"), Path.GetDirectoryName(target)!);

        Assert.Equal("bad_path", await CodeOf(() => rig.Engine.DataRemoveHomeEntryAsync(rig.Id, "Ada", PathOf("Ada", "linked"), Ct)));

        Assert.True(File.Exists(target));
    }

    [Fact]
    public async Task ALinkInsideTheEntry_IsNotFollowed_NotRemoved_AndListed()
    {
        var rig = await NewComputer();
        var target = Put(Path.Combine(_dir, "outside", "precious"), 4);
        Put(Path.Combine(Home(rig, "Ada"), "big", "f"), 6);
        Link(Path.Combine(Home(rig, "Ada"), "big", "inner"), Path.GetDirectoryName(target)!);

        var result = await rig.Engine.DataRemoveHomeEntryAsync(rig.Id, "Ada", PathOf("Ada", "big"), Ct);

        Assert.True(File.Exists(target));
        Assert.Equal(6L, result.RemovedBytes);
        var skip = Assert.Single(result.Skipped);
        Assert.Equal(("members/Ada/home/big/inner", RunProfileCleanup.ReasonLink), (skip.Path, skip.Reason));
        Assert.True(Directory.Exists(Path.Combine(Home(rig, "Ada"), "big")));
    }

    [Fact]
    public async Task AHomeOrMemberFolderThatIsALink_IsRefusedAsBadPath_AndItsTargetIsUntouched()
    {
        var rig = await NewComputer();
        var target = Put(Path.Combine(_dir, "outside", "home", "big", "f"), 4);
        Directory.CreateDirectory(Path.Combine(rig.TeamRoot, "members", "Ada"));
        Link(Home(rig, "Ada"), Path.Combine(_dir, "outside", "home"));
        var folder = Put(Path.Combine(_dir, "outside2", "home", "big", "f"), 4);
        Link(Path.Combine(rig.TeamRoot, "members", "Old"), Path.Combine(_dir, "outside2"));

        Assert.Equal("bad_path", await CodeOf(() => rig.Engine.DataRemoveHomeEntryAsync(rig.Id, "Ada", PathOf("Ada", "big"), Ct)));
        Assert.Equal("no_such_member", await CodeOf(() => rig.Engine.DataRemoveHomeEntryAsync(rig.Id, "Old", PathOf("Old", "big"), Ct)));

        Assert.True(File.Exists(target));
        Assert.True(File.Exists(folder));
    }

    [Fact]
    public async Task ALockedEntry_IsSkippedAndReported_NotAnError()
    {
        var rig = await NewComputer();
        Put(Path.Combine(Home(rig, "Ada"), "big", "free"), 5);
        Put(Path.Combine(Home(rig, "Ada"), "big", "held"), 7);
        rig.Files.Lock = "held";

        var result = await rig.Engine.DataRemoveHomeEntryAsync(rig.Id, "Ada", PathOf("Ada", "big"), Ct);

        Assert.Equal(5L, result.RemovedBytes);
        var skip = Assert.Single(result.Skipped);
        Assert.Equal(("members/Ada/home/big/held", RunProfileCleanup.ReasonInUse), (skip.Path, skip.Reason));
        Assert.True(File.Exists(Path.Combine(Home(rig, "Ada"), "big", "held")));
        Assert.Empty(rig.Engine.DataCleanupStatus(rig.Id));
    }

    [Fact]
    public async Task AMemberWithARunOrALaunch_IsRefusedBusy_AndALaunchStartingMidway_LeavesTheRestListed()
    {
        var rig = await NewComputer();
        Put(Path.Combine(Home(rig, "Ada"), "big", "a"), 5);
        Put(Path.Combine(Home(rig, "Ada"), "big", "b"), 5);

        rig.Flags.Enter("Alpha", "Ada");
        Assert.Equal("busy", await CodeOf(() => rig.Engine.DataRemoveHomeEntryAsync(rig.Id, "Ada", PathOf("Ada", "big"), Ct)));
        rig.Flags.Exit("Alpha", "Ada");
        rig.Registry.Add("Alpha/Ada");
        Assert.Equal("busy", await CodeOf(() => rig.Engine.DataRemoveHomeEntryAsync(rig.Id, "Ada", PathOf("Ada", "big"), Ct)));
        rig.Registry.Clear();
        Assert.True(File.Exists(Path.Combine(Home(rig, "Ada"), "big", "a")));
        Assert.Empty(rig.Engine.DataCleanupStatus(rig.Id));

        rig.Files.OnDelete = _ => { rig.Files.OnDelete = null; rig.Registry.Add("Alpha/Ada"); };
        var result = await rig.Engine.DataRemoveHomeEntryAsync(rig.Id, "Ada", PathOf("Ada", "big"), Ct);

        Assert.Contains(result.Skipped, s => s.Reason == "Ada started running");
        Assert.Equal(1, result.RemovedEntries);
        Assert.True(Directory.Exists(Path.Combine(Home(rig, "Ada"), "big")));
    }

    [Fact]
    public async Task TheStatus_ShowsHomeEntry_AndTheSameMemberIsRefusedBothWays_WhileAnotherMemberGoesOn()
    {
        var rig = await NewComputer();
        await rig.Engine.AddMemberAsync("Alpha", "Bea", ct: Ct);
        Put(Path.Combine(Home(rig, "Ada"), "big", "hold"), 5);
        Put(Path.Combine(Home(rig, "Ada"), "yt", "x", "f"), 5);
        Put(Path.Combine(Home(rig, "Bea"), "big", "f"), 5);
        rig.Files.Hold = "hold";

        var removal = Task.Run(() => rig.Engine.DataRemoveHomeEntryAsync(rig.Id, "Ada", PathOf("Ada", "big"), Ct), Ct);
        Assert.True(await rig.Files.Held.WaitAsync(TimeSpan.FromSeconds(30), Ct));

        var running = Assert.Single(rig.Engine.DataCleanupStatus(rig.Id));
        Assert.Equal("Ada", running.Member);
        Assert.Equal(["homeEntry"], running.Kinds);
        Assert.Equal("cleanup_running", await CodeOf(() => rig.Engine.DataCleanupAsync(rig.Id, "ada", ["temp"], Ct)));
        Assert.Equal("cleanup_running", await CodeOf(() => rig.Engine.DataRemoveHomeEntryAsync(rig.Id, "ADA", PathOf("ADA", "yt"), Ct)));
        var bea = await rig.Engine.DataRemoveHomeEntryAsync(rig.Id, "Bea", PathOf("Bea", "big"), Ct);
        Assert.Equal(2, bea.RemovedEntries);
        rig.Files.Release.Set();
        await removal;
        Assert.Empty(rig.Engine.DataCleanupStatus(rig.Id));

        // The other way: a clean-up going refuses a removal of the same member.
        rig.Files.Release.Reset();
        rig.Files.Hold = Path.Combine("yt", "x");
        var cleanup = Task.Run(() => rig.Engine.DataCleanupAsync(rig.Id, "Ada", ["temp"], Ct), Ct);
        Assert.True(await rig.Files.Held.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        Assert.Equal("cleanup_running", await CodeOf(() => rig.Engine.DataRemoveHomeEntryAsync(rig.Id, "Ada", PathOf("Ada", "yt"), Ct)));
        rig.Files.Release.Set();
        await cleanup;
    }

    [Fact]
    public async Task ADeletedMembersTempAndProfiles_AreCleaned_ItsSignInAndCloneAreNot_AndWorktreesAreRefused()
    {
        var rig = await NewComputer();
        var home = Home(rig, "Old");
        Put(Path.Combine(home, "yt", "a", "f"), 10);
        Put(Path.Combine(home, "AppData", "Local", "Packages", "sandbox.abc", "p"), 20);
        Put(Path.Combine(home, "AppData", "Roaming", "GitHub CLI", "hosts.yml"), 3);
        Put(Path.Combine(home, ".claude", "settings.json"), 2);
        Put(Path.Combine(home, "wt1", "w"), 4);
        Put(Path.Combine(rig.TeamRoot, "members", "Old", "repo", "r"), 6);

        Assert.Equal("bad_kinds", await CodeOf(() => rig.Engine.DataCleanupAsync(rig.Id, "Old", ["temp", "worktrees"], Ct)));
        Assert.True(File.Exists(Path.Combine(home, "yt", "a", "f")));

        var result = await rig.Engine.DataCleanupAsync(rig.Id, "old", ["temp", "profiles"], Ct);

        Assert.Equal((30L, 2), (result.RemovedBytes, result.RemovedEntries));
        Assert.False(Directory.Exists(Path.Combine(home, "yt", "a")));
        Assert.False(Directory.Exists(Path.Combine(home, "AppData", "Local", "Packages", "sandbox.abc")));
        Assert.True(File.Exists(Path.Combine(home, "AppData", "Roaming", "GitHub CLI", "hosts.yml")));
        Assert.True(File.Exists(Path.Combine(home, ".claude", "settings.json")));
        Assert.True(File.Exists(Path.Combine(home, "wt1", "w")));
        Assert.True(File.Exists(Path.Combine(rig.TeamRoot, "members", "Old", "repo", "r")));
    }

    [Fact]
    public async Task ADeletedMembersCleanup_IsRefusedBusy_WhileTheNameRuns_AndForAHomeThatIsALink()
    {
        var rig = await NewComputer();
        Put(Path.Combine(Home(rig, "Old"), "yt", "a", "f"), 10);
        rig.Registry.Add("Alpha/Old");
        Assert.Equal("busy", await CodeOf(() => rig.Engine.DataCleanupAsync(rig.Id, "Old", ["temp"], Ct)));
        Assert.True(File.Exists(Path.Combine(Home(rig, "Old"), "yt", "a", "f")));

        var outside = Put(Path.Combine(_dir, "outside", "yt", "a", "f"), 10);
        Directory.CreateDirectory(Path.Combine(rig.TeamRoot, "members", "Gone"));
        Link(Home(rig, "Gone"), Path.Combine(_dir, "outside"));
        Assert.Equal("bad_path", await CodeOf(() => rig.Engine.DataCleanupAsync(rig.Id, "Gone", ["temp"], Ct)));
        Assert.True(File.Exists(outside));
    }

    [Fact]
    public async Task TheRemovalIsRefused_WithoutACleanup()
    {
        var rig = await NewComputer();
        var f = Put(Path.Combine(Home(rig, "Ada"), "big", "f"), 3);

        rig.Engine.ProfileCleanup = null;
        Assert.Equal("no_cleanup", await CodeOf(() => rig.Engine.DataRemoveHomeEntryAsync(rig.Id, "Ada", PathOf("Ada", "big"), Ct)));
        Assert.True(File.Exists(f));
    }
}
