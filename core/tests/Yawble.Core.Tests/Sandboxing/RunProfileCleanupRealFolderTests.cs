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

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
