using Yawble.Core.Ops;
using Xunit;

namespace Yawble.Core.Tests.Ops;

/// <summary>Links for tests, made with the file system's own calls; each says false where the file system refuses one.</summary>
internal static class TestLinks
{
    /// <summary>Makes <paramref name="link"/> lead to the folder <paramref name="target"/>: a junction on Windows, a symbolic link elsewhere.</summary>
    public static bool TryFolderLink(string link, string target)
    {
        if (OperatingSystem.IsWindows()) return TestFiles.TryCreateJunction(link, target);
        try { Directory.CreateSymbolicLink(link, target); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Makes <paramref name="link"/> a symbolic link to the file <paramref name="target"/> (which need not exist).</summary>
    public static bool TryFileLink(string link, string target)
    {
        try { File.CreateSymbolicLink(link, target); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Deletes a test's folder tree: the folder links in it first (each link itself, never what is behind it), then the rest.</summary>
    public static void DeleteTree(string dir)
    {
        if (!Directory.Exists(dir)) return;
        var all = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 };
        foreach (var link in new DirectoryInfo(dir).EnumerateDirectories("*", all).Where(d => d.LinkTarget is not null).Select(d => d.FullName).ToList())
            Directory.Delete(link);
        TestFiles.DeleteTree(dir);
    }

    /// <summary>
    /// A folder link at <paramref name="link"/>; where the file system refuses one (an agent's sandbox), a plain folder
    /// the link check is told to see as one. Returns the folder behind it. The caller clears
    /// <see cref="PathLinks.SeenAsLink"/> when it is done.
    /// </summary>
    public static string FolderLinkOrStandIn(string link, string target)
    {
        if (TryFolderLink(link, target)) return target;
        Directory.CreateDirectory(link);
        PathLinks.SeenAsLink.Value = p => string.Equals(Path.GetFullPath(p), link, StringComparison.OrdinalIgnoreCase);
        return link;
    }
}

/// <summary>
/// The core's writes into a folder an agent can write: below plain folders only, by temp file and rename, and never
/// through a link at the file's own name.
/// </summary>
public sealed class HostWritesTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-hostwrites-").FullName;
    private readonly string _root;
    private readonly string _outside;

    public HostWritesTests()
    {
        _root = Directory.CreateDirectory(Path.Combine(_dir, "home")).FullName;
        _outside = Directory.CreateDirectory(Path.Combine(_dir, "person")).FullName;
    }

    public void Dispose()
    {
        PathLinks.SeenAsLink.Value = null;
        HostWrites.BeforeRename.Value = null;
        TestLinks.DeleteTree(_dir);
    }

    private string[] Leftovers(string dir) => [.. Directory.GetFiles(dir).Select(Path.GetFileName).Where(n => n!.Contains(".yawble-"))!];

    [Fact]
    public void AWriteMakesItsFolders_ReplacesWhatIsThere_AndLeavesNoTempFile()
    {
        var file = Path.Combine(_root, ".tool", "config", "settings.json");

        HostWrites.WriteAllText(_root, file, "first");
        HostWrites.WriteAllText(_root, file, "second");

        Assert.Equal("second", File.ReadAllText(file));
        Assert.Empty(Leftovers(Path.GetDirectoryName(file)!));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.Combine(_root, ".tool")));
        }
    }

    [Fact]
    public void ALinkAtTheFilesOwnName_IsReplaced_AndWhatItPointsAtIsNotWritten()
    {
        var theirs = Path.Combine(_outside, "notes.txt");
        File.WriteAllText(theirs, "the person's own");
        var file = Path.Combine(_root, "settings.json");
        if (!TestLinks.TryFileLink(file, theirs)) Assert.Skip("this file system refuses a symbolic link");

        HostWrites.WriteAllText(_root, file, "seed");

        Assert.Equal("the person's own", File.ReadAllText(theirs));
        Assert.False(PathLinks.IsLink(file));
        Assert.Equal("seed", File.ReadAllText(file));
    }

    [Fact]
    public void ADanglingLinkAtTheFilesOwnName_IsReplaced_AndNothingIsMadeWhereItPoints()
    {
        var theirs = Path.Combine(_outside, "not-there-yet.txt");
        var file = Path.Combine(_root, "settings.json");
        if (!TestLinks.TryFileLink(file, theirs)) Assert.Skip("this file system refuses a symbolic link");

        HostWrites.WriteAllText(_root, file, "seed");

        Assert.False(File.Exists(theirs));
        Assert.Equal("seed", File.ReadAllText(file));
    }

    [Fact]
    public void ALinkInAParentFolder_RefusesTheWrite_AndNothingIsWrittenBehindIt()
    {
        var behind = TestLinks.FolderLinkOrStandIn(Path.Combine(_root, ".tool"), Directory.CreateDirectory(Path.Combine(_outside, "tool")).FullName);
        File.WriteAllText(Path.Combine(behind, "settings.json"), "the person's own");

        var e = Assert.Throws<HostWriteRefusedException>(() => HostWrites.WriteAllText(_root, Path.Combine(_root, ".tool", "settings.json"), "seed"));
        Assert.Throws<HostWriteRefusedException>(() => HostWrites.WriteAllText(_root, Path.Combine(_root, ".tool", "deeper", "new.json"), "seed"));
        Assert.Throws<HostWriteRefusedException>(() => HostWrites.CreateDirectory(_root, Path.Combine(_root, ".tool", "deeper")));

        Assert.Contains("is a link, which is not followed", e.Message);
        Assert.Equal("the person's own", File.ReadAllText(Path.Combine(behind, "settings.json")));
        Assert.Equal(["settings.json"], Directory.GetFileSystemEntries(behind).Select(Path.GetFileName));
    }

    [Fact]
    public void OnWindows_AJunctionInAParentFolder_RefusesTheWrite()
    {
        var behind = Directory.CreateDirectory(Path.Combine(_outside, "tool")).FullName;
        Directory.CreateDirectory(Path.Combine(_root, "a"));
        if (!OperatingSystem.IsWindows() || !TestFiles.TryCreateJunction(Path.Combine(_root, "a", "b"), behind))
            Assert.Skip("a junction is a Windows link, and this file system has or allows none");

        Assert.Throws<HostWriteRefusedException>(() => HostWrites.WriteAllText(_root, Path.Combine(_root, "a", "b", "c", "settings.json"), "seed"));

        Assert.Empty(Directory.GetFileSystemEntries(behind));
    }

    [Fact]
    public void OnWindows_AJunctionAtTheFilesOwnName_IsReplacedByTheFile_AndTheFolderBehindItStays()
    {
        var behind = Directory.CreateDirectory(Path.Combine(_outside, "tool")).FullName;
        File.WriteAllText(Path.Combine(behind, "kept.txt"), "the person's own");
        var file = Path.Combine(_root, "settings.json");
        if (!OperatingSystem.IsWindows() || !TestFiles.TryCreateJunction(file, behind))
            Assert.Skip("a junction is a Windows link, and this file system has or allows none");

        HostWrites.WriteAllText(_root, file, "seed");

        Assert.Equal("seed", File.ReadAllText(file));
        Assert.Equal("the person's own", File.ReadAllText(Path.Combine(behind, "kept.txt")));
    }

    [Fact]
    public void AWriteThatFails_LeavesTheFileAsItWas_AndNoTempFile()
    {
        var file = Path.Combine(_root, "settings.json");
        HostWrites.WriteAllText(_root, file, "as it was");
        HostWrites.BeforeRename.Value = _ => throw new IOException("the disk is full");

        Assert.Throws<IOException>(() => HostWrites.WriteAllText(_root, file, "half"));

        Assert.Equal("as it was", File.ReadAllText(file));
        Assert.Empty(Leftovers(_root));
    }

    [Fact]
    public void AFolderThatBecomesALinkWhileTheFileIsWritten_RefusesTheWrite()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, ".tool")).FullName;
        var file = Path.Combine(folder, "settings.json");
        HostWrites.BeforeRename.Value = _ => PathLinks.SeenAsLink.Value = p => string.Equals(Path.GetFullPath(p), folder, StringComparison.OrdinalIgnoreCase);

        Assert.Throws<HostWriteRefusedException>(() => HostWrites.WriteAllText(_root, file, "seed"));

        Assert.Empty(Directory.GetFileSystemEntries(folder));
    }

    [Fact]
    public void AFolderAtTheFilesOwnName_AndAPathOutsideTheRoot_AreRefused()
    {
        Directory.CreateDirectory(Path.Combine(_root, "settings.json"));

        Assert.Throws<HostWriteRefusedException>(() => HostWrites.WriteAllText(_root, Path.Combine(_root, "settings.json"), "seed"));
        Assert.Throws<HostWriteRefusedException>(() => HostWrites.WriteAllText(_root, Path.Combine(_outside, "settings.json"), "seed"));
        Assert.Throws<HostWriteRefusedException>(() => HostWrites.WriteAllText(_root, Path.Combine(_root, "..", "person", "settings.json"), "seed"));

        Assert.Empty(Directory.GetFileSystemEntries(_outside));
    }

    [Fact]
    public void ARead_GivesAPlainFile_AndRefusesALinkAFolderAndAFileOverTheLimit()
    {
        var file = Path.Combine(_root, "state.json");
        Assert.Null(HostWrites.Read(_root, file, 100));
        File.WriteAllText(file, "0123456789");
        Assert.Equal(10, HostWrites.Read(_root, file, 10)!.Length);
        Assert.Throws<HostWriteRefusedException>(() => HostWrites.Read(_root, file, 9));
        Assert.Throws<HostWriteRefusedException>(() => HostWrites.Read(_root, _root, 100));

        PathLinks.SeenAsLink.Value = p => string.Equals(Path.GetFullPath(p), file, StringComparison.OrdinalIgnoreCase);
        Assert.Throws<HostWriteRefusedException>(() => HostWrites.Read(_root, file, 100));
    }

    [Fact]
    public void ARead_NeverGivesTheFileALinkPointsAt()
    {
        var theirs = Path.Combine(_outside, "secret.json");
        File.WriteAllText(theirs, "the person's own");
        var file = Path.Combine(_root, "state.json");
        if (!TestLinks.TryFileLink(file, theirs)) Assert.Skip("this file system refuses a symbolic link");

        Assert.Throws<HostWriteRefusedException>(() => HostWrites.Read(_root, file, 100));
    }

    [Fact]
    public void ADelete_RemovesALinkItself_AndRefusesAPathThroughALinkedFolder()
    {
        var theirs = Path.Combine(_outside, "auth.json");
        File.WriteAllText(theirs, "the person's own");
        var behind = TestLinks.FolderLinkOrStandIn(Path.Combine(_root, ".tool"), _outside);
        // Where the file system refuses a link, the stand-in folder is what is "behind" it: put the file there, so the
        // refused delete has a real file it would otherwise have removed.
        if (!string.Equals(behind, _outside, StringComparison.OrdinalIgnoreCase))
            File.WriteAllText(Path.Combine(behind, "auth.json"), "the person's own");

        Assert.Throws<HostWriteRefusedException>(() => HostWrites.Delete(_root, Path.Combine(_root, ".tool", "auth.json")));
        Assert.Throws<HostWriteRefusedException>(() => HostWrites.Exists(_root, Path.Combine(_root, ".tool", "auth.json")));
        Assert.Equal("the person's own", File.ReadAllText(Path.Combine(behind, "auth.json")));

        var plain = Path.Combine(_root, "plain.json");
        File.WriteAllText(plain, "x");
        Assert.True(HostWrites.Exists(_root, plain));
        HostWrites.Delete(_root, plain);
        Assert.False(HostWrites.Exists(_root, plain));

        var link = Path.Combine(_root, "auth.json");
        if (!TestLinks.TryFileLink(link, theirs)) return; // this file system refuses a symbolic link: the rest needs one
        Assert.True(HostWrites.Exists(_root, link));
        HostWrites.Delete(_root, link);
        Assert.False(PathLinks.IsLink(link));
        Assert.Equal("the person's own", File.ReadAllText(theirs));
    }
}
