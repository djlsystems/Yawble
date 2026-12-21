using Yawble.Core.Ops;
using Yawble.Core.Sandboxing;
using Xunit;

namespace Yawble.Core.Tests.AgentCommands;

/// <summary>The clean-up on real folders: read-only files (git's objects) go, a held file is in use, a link's target is never touched.</summary>
public sealed class RunProfileCleanupRealFolderTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-cleanup-").FullName;
    private readonly string _home;

    public RunProfileCleanupRealFolderTests() => _home = Path.Combine(_dir, "home");

    public void Dispose()
    {
        try { TreeRemoval.Delete(_dir); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static RunProfileCleanup Make(Action<TimeSpan>? wait = null, TimeProvider? clock = null, Func<string, string, bool>? hasRun = null, MemberRunFlags? flags = null) =>
        new(new DiskProfileFiles(), clock ?? TimeProvider.System, hasRun ?? ((_, _) => false), flags ?? new MemberRunFlags(), null, wait ?? (_ => { }));

    private static string Put(string path, int bytes, bool readOnly = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, new string('x', bytes));
        if (readOnly) File.SetAttributes(path, FileAttributes.ReadOnly);
        return path;
    }

    /// <summary>A test repository's object store: a folder of folders of read-only files.</summary>
    private void FillGitObjects(string folder)
    {
        Put(Path.Combine(folder, "repo", ".git", "objects", "ab", "cdef"), 10, readOnly: true);
        Put(Path.Combine(folder, "repo", ".git", "objects", "pack", "pack-1.pack"), 20, readOnly: true);
        Put(Path.Combine(folder, "repo", "plain.txt"), 5);
    }

    [Fact]
    public void CleaningTemp_RemovesFoldersWithReadOnlyFiles_AndCountsTheirBytes()
    {
        FillGitObjects(Path.Combine(_home, "yt", "t1"));
        FillGitObjects(Path.Combine(_home, "yt", "t2"));
        Put(Path.Combine(_home, "yt", "single.pack"), 7, readOnly: true);

        var result = Make().CleanKinds("Alpha", "Ada", _home, ["temp"])!;

        Assert.Empty(result.Skipped);
        Assert.Equal(3, result.RemovedEntries);
        Assert.Equal(35L * 2 + 7, result.RemovedBytes);
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(_home, "yt")));
    }

    [Fact]
    public void TheSweep_RemovesOldTempFoldersWithReadOnlyFiles()
    {
        var old = Path.Combine(_home, "yt", "old");
        FillGitObjects(old);
        var packages = Path.Combine(_home, "AppData", "Local", "Packages", "sandbox.abc");
        Put(Path.Combine(packages, "x", "ro"), 3, readOnly: true);
        var later = new FixedClock(DateTimeOffset.UtcNow + TimeSpan.FromDays(3));

        var result = Make(clock: later).SweepMember("Alpha", "Ada", _home);

        Assert.Equal((1, 1, 0), (result.Profiles, result.TempEntries, result.Skipped));
        Assert.False(Directory.Exists(old));
        Assert.False(Directory.Exists(packages));
    }

    [Fact]
    public void RemovingAFolder_RemovesReadOnlyFiles_AndTheFolderItself()
    {
        var folder = Path.Combine(_dir, "members", "Old");
        FillGitObjects(folder);

        var result = Make().RemoveFolder("Alpha", "Old", folder)!;

        Assert.Empty(result.Skipped);
        Assert.Equal(35L, result.RemovedBytes);
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void AFileHeldOpen_IsLockedOrInUse_AndTriedOnceMore_AfterTheWait()
    {
        if (!OperatingSystem.IsWindows()) return;
        var held = Put(Path.Combine(_home, "yt", "held.log"), 5);
        var other = Put(Path.Combine(_home, "yt", "free.log"), 4);
        var stream = new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.None);
        var waits = new List<TimeSpan>();
        try
        {
            // The holder lets go during the wait: the retry removes it.
            var freed = Make(wait: w => { waits.Add(w); stream.Dispose(); }).CleanKinds("Alpha", "Ada", _home, ["temp"])!;
            Assert.Empty(freed.Skipped);
            Assert.Equal((2, 9L), (freed.RemovedEntries, freed.RemovedBytes));
            Assert.Equal([RunProfileCleanup.RetryWait], waits);
            Assert.False(File.Exists(held));
            Assert.False(File.Exists(other));
        }
        finally { stream.Dispose(); }
    }

    [Fact]
    public void AFileStillHeldAfterTheWait_IsSkippedOnce_AndTheWaitHappensOnce()
    {
        if (!OperatingSystem.IsWindows()) return;
        var held1 = Put(Path.Combine(_home, "yt", "a.log"), 5);
        var held2 = Put(Path.Combine(_home, "yt", "b.log"), 6);
        Put(Path.Combine(_home, "yt", "c.log"), 7);
        using var s1 = new FileStream(held1, FileMode.Open, FileAccess.Read, FileShare.None);
        using var s2 = new FileStream(held2, FileMode.Open, FileAccess.Read, FileShare.None);
        var waits = 0;

        var result = Make(wait: _ => waits++).CleanKinds("Alpha", "Ada", _home, ["temp"])!;

        Assert.Equal(1, waits);
        Assert.Equal((1, 7L), (result.RemovedEntries, result.RemovedBytes));
        Assert.Equal([(held1, RunProfileCleanup.ReasonInUse), (held2, RunProfileCleanup.ReasonInUse)], result.Skipped.Select(s => (s.Path, s.Reason)));
        Assert.True(File.Exists(held1));
    }

    [Fact]
    public void AFolderRemovedOnlyInPart_CountsTheBytesReallyFreed_AndIsOneSkippedEntry()
    {
        if (!OperatingSystem.IsWindows()) return;
        var folder = Path.Combine(_home, "yt", "t1");
        Put(Path.Combine(folder, "free", "a"), 30, readOnly: true);
        var held = Put(Path.Combine(folder, "held"), 10);
        using var stream = new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.None);

        var result = Make().CleanKinds("Alpha", "Ada", _home, ["temp"])!;

        Assert.Equal((0, 30L), (result.RemovedEntries, result.RemovedBytes));
        var skip = Assert.Single(result.Skipped);
        Assert.Equal((folder, RunProfileCleanup.ReasonInUse), (skip.Path, skip.Reason));
        Assert.False(File.Exists(Path.Combine(folder, "free", "a")));
    }

    [Fact]
    public void ALinkInTheTempFolder_IsSkipped_AndWhatItPointsAtIsNeverTouched()
    {
        var outside = Path.Combine(_dir, "outside");
        var keep = Put(Path.Combine(outside, "keep.txt"), 3, readOnly: true);
        Directory.CreateDirectory(Path.Combine(_home, "yt", "t1"));
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(_home, "yt", "toplink"), outside);
            Directory.CreateSymbolicLink(Path.Combine(_home, "yt", "t1", "inner"), outside);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }

        var result = Make().CleanKinds("Alpha", "Ada", _home, ["temp"])!;

        Assert.Equal([(Path.Combine(_home, "yt", "toplink"), RunProfileCleanup.ReasonLink)], result.Skipped.Select(s => (s.Path, s.Reason)));
        Assert.True(File.Exists(keep));
        Assert.True(Directory.Exists(Path.Combine(_home, "yt", "toplink")));
        Assert.False(Directory.Exists(Path.Combine(_home, "yt", "t1")));
    }

    [Fact]
    public void AnEntryTheFileSystemRefuses_IsAccessDenied_AndIsNotTriedAgain()
    {
        var files = new RefusingFiles(new UnauthorizedAccessException("no"));
        files.Add(Path.Combine(_home, "yt"), "a");
        var waits = 0;
        var cleanup = new RunProfileCleanup(files, TimeProvider.System, (_, _) => false, new MemberRunFlags(), null, _ => waits++);

        var result = cleanup.CleanKinds("Alpha", "Ada", _home, ["temp"])!;

        Assert.Equal([(Path.Combine(_home, "yt", "a"), RunProfileCleanup.ReasonDenied)], result.Skipped.Select(s => (s.Path, s.Reason)));
        Assert.Equal(0, waits);
        Assert.Equal(1, files.Attempts);
    }

    [Fact]
    public void AnEntryInUse_IsNotTriedAgain_WhenALaunchStartsDuringTheWait()
    {
        var files = new RefusingFiles(new IOException("in use"));
        files.Add(Path.Combine(_home, "yt"), "a");
        var going = false;
        var cleanup = new RunProfileCleanup(files, TimeProvider.System, (_, _) => going, new MemberRunFlags(), null, _ => going = true);

        var result = cleanup.CleanKinds("Alpha", "Ada", _home, ["temp"])!;

        Assert.Equal(1, files.Attempts);
        Assert.Equal([(Path.Combine(_home, "yt", "a"), RunProfileCleanup.ReasonInUse)], result.Skipped.Select(s => (s.Path, s.Reason)));
    }

    /// <summary>The removal of a tree with read-only files reports what is refused, never throws for it.</summary>
    [Fact]
    public void RemovingAFolder_WithAFileHeld_ListsItOnce_AndKeepsTheFoldersAboveIt()
    {
        if (!OperatingSystem.IsWindows()) return;
        var folder = Path.Combine(_dir, "members", "Old");
        Put(Path.Combine(folder, "home", "free"), 4, readOnly: true);
        var held = Put(Path.Combine(folder, "home", "sub", "held"), 6);
        using var stream = new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.None);
        var waits = 0;

        var result = Make(wait: _ => waits++).RemoveFolder("Alpha", "Old", folder)!;

        Assert.Equal(1, waits);
        Assert.Equal([(held, RunProfileCleanup.ReasonInUse)], result.Skipped.Select(s => (s.Path, s.Reason)));
        Assert.Equal(4L, result.RemovedBytes);
        Assert.True(Directory.Exists(folder));
        Assert.False(File.Exists(Path.Combine(folder, "home", "free")));
    }

    private sealed class RefusingFiles(Exception refusal) : IProfileFiles
    {
        private readonly Dictionary<string, List<ProfileEntry>> _folders = new(StringComparer.OrdinalIgnoreCase);
        public int Attempts;

        public void Add(string folder, string name)
        {
            if (!_folders.TryGetValue(folder, out var list)) _folders[folder] = list = [];
            list.Add(new ProfileEntry(name, Path.Combine(folder, name), false, false, DateTime.UtcNow));
        }

        public IReadOnlyList<ProfileEntry> Children(string folder) => _folders.TryGetValue(folder, out var l) ? [.. l] : [];
        public long Size(ProfileEntry entry) => 1;

        public void Delete(ProfileEntry entry)
        {
            Attempts++;
            throw refusal;
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
