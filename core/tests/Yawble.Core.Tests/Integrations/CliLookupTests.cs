using Xunit;
using Yawble.Core.Integrations;

namespace Yawble.Core.Tests.Integrations;

/// <summary>The CLI lookup with a faked OS, PATH, files and folders: every case runs on any OS.</summary>
public sealed class CliLookupTests
{
    private sealed class Fake
    {
        public CliLookupOs Os = CliLookupOs.Mac;
        public string? Path = "/usr/bin:/bin";
        public string? PathExt;
        public HashSet<string> Files = [];
        public HashSet<string> Folders = [];
        public Dictionary<string, string[]> Lines = [];
        public Dictionary<string, string[]> Dirs = [];

        public CliLookupHost Host => new(Os, () => Path, () => PathExt,
            f => Lines.TryGetValue(f, out var l) ? l : [],
            d => Dirs.TryGetValue(d, out var l) ? l : [],
            f => Files.Contains(f),
            d => Folders.Contains(d));
    }

    [Fact]
    public void FoundOnlyInHomebrewWithAShortPath()
    {
        var f = new Fake { Files = ["/opt/homebrew/bin/gh"] };
        Assert.Equal("/opt/homebrew/bin/gh", CliLookup.Find("gh", f.Host));
        Assert.Null(CliLookup.Find("az", f.Host));
    }

    [Fact]
    public void LinuxLooksInLinuxbrewNotInOptHomebrew()
    {
        var f = new Fake { Os = CliLookupOs.Linux, Files = ["/home/linuxbrew/.linuxbrew/bin/az", "/opt/homebrew/bin/gh"] };
        Assert.Equal("/home/linuxbrew/.linuxbrew/bin/az", CliLookup.Find("az", f.Host));
        Assert.Null(CliLookup.Find("gh", f.Host));
    }

    [Fact]
    public void TheAppsPathWinsOverEveryOtherFolder()
    {
        var f = new Fake { Path = "/mine/bin:/usr/bin", Files = ["/mine/bin/gh", "/opt/homebrew/bin/gh", "/usr/local/bin/gh"] };
        f.Lines["/etc/paths"] = ["/usr/local/bin"];
        Assert.Equal("/mine/bin/gh", CliLookup.Find("gh", f.Host));
    }

    [Fact]
    public void EtcPathsThenPathsDInSortedOrderThenKnownFolders()
    {
        var f = new Fake { Path = "/usr/bin" };
        f.Lines["/etc/paths"] = ["/etc-a", "", "relative/dir"];
        f.Dirs["/etc/paths.d"] = ["/etc/paths.d/20-b", "/etc/paths.d/10-a"];
        f.Lines["/etc/paths.d/10-a"] = ["/pd-a"];
        f.Lines["/etc/paths.d/20-b"] = ["/pd-b", "/usr/bin"];
        Assert.Equal(["/usr/bin", "/etc-a", "/pd-a", "/pd-b", "/opt/homebrew/bin", "/usr/local/bin"], CliLookup.Folders(f.Host));

        f.Files = ["/pd-b/tool", "/etc-a/tool"];
        Assert.Equal("/etc-a/tool", CliLookup.Find("tool", f.Host));
        f.Files = ["/pd-b/tool"];
        Assert.Equal("/pd-b/tool", CliLookup.Find("tool", f.Host));
    }

    [Fact]
    public void MissingOrUnreadableEtcFilesAreLeftOut()
    {
        var f = new Fake { Path = null, Files = ["/usr/local/bin/gh"] };
        Assert.Equal(["/opt/homebrew/bin", "/usr/local/bin"], CliLookup.Folders(f.Host));
        Assert.Equal("/usr/local/bin/gh", CliLookup.Find("gh", f.Host));
        var broken = f.Host with { ReadLines = _ => [], FilesIn = _ => [] };
        Assert.Equal("/usr/local/bin/gh", CliLookup.Find("gh", broken));
    }

    [Fact]
    public void AFoundPathIsReturnedAsItIsWithTrailingSlashesAndLinksKept()
    {
        var f = new Fake { Path = "/opt/homebrew/bin/", Files = ["/opt/homebrew/bin/gh"] };
        Assert.Equal("/opt/homebrew/bin/gh", CliLookup.Find("gh", f.Host));
    }

    [Fact]
    public void AFullPathIsReturnedWhenTheFileIsThere()
    {
        var f = new Fake { Files = ["/x/gh"] };
        Assert.Equal("/x/gh", CliLookup.Find("/x/gh", f.Host));
        Assert.Null(CliLookup.Find("/x/az", f.Host));
    }

    [Fact]
    public void WindowsSearchesOnlyThePathWithPathExt()
    {
        var f = new Fake { Os = CliLookupOs.Windows, Path = @"C:\a;C:\b", PathExt = ".EXE;.CMD", Files = [@"C:\b\az.cmd", "/opt/homebrew/bin/az"] };
        Assert.Equal(@"C:\b\az.cmd", CliLookup.Find("az", f.Host));
        Assert.Equal([@"C:\a", @"C:\b"], CliLookup.Folders(f.Host));
        f.Files = ["/opt/homebrew/bin/az"];
        Assert.Null(CliLookup.Find("az", f.Host));
    }

    [Fact]
    public void ChildPathAppendsMissingExistingFoldersAndNeverPutsThemFirst()
    {
        var f = new Fake { Path = "/usr/bin", Folders = ["/opt/homebrew/bin", "/usr/local/bin", "/tools/bin"] };
        Assert.Equal("/usr/bin:/tools/bin:/opt/homebrew/bin:/usr/local/bin", CliLookup.ChildPath("/usr/bin", "/tools/bin/gh", f.Host));
    }

    [Fact]
    public void ChildPathAddsNoDoublesAndSkipsFoldersThatAreNotThere()
    {
        var f = new Fake { Folders = ["/opt/homebrew/bin", "/usr/local/bin"] };
        Assert.Equal("/opt/homebrew/bin/:/usr/local/bin", CliLookup.ChildPath("/opt/homebrew/bin/:/usr/local/bin", "/opt/homebrew/bin/gh", f.Host));
        f.Folders = ["/usr/local/bin"];
        Assert.Equal("/a:/usr/local/bin", CliLookup.ChildPath("/a", "gh", f.Host));
    }

    [Fact]
    public void ChildPathIsUnchangedOnWindowsAndWithoutAPath()
    {
        var f = new Fake { Os = CliLookupOs.Windows, Folders = ["/usr/local/bin"] };
        Assert.Equal(@"C:\a", CliLookup.ChildPath(@"C:\a", @"C:\x\gh.exe", f.Host));
        Assert.Null(CliLookup.ChildPath(null, "gh", new Fake { Folders = ["/usr/local/bin"] }.Host));
    }

    [Fact]
    public void ExtendChildPathOnlyTouchesAnExistingPath()
    {
        var f = new Fake { Folders = ["/usr/local/bin"] };
        var env = new Dictionary<string, string?> { ["PATH"] = "/a", ["HOME"] = "/h" };
        CliLookup.ExtendChildPath(env, "gh", f.Host);
        Assert.Equal("/a:/usr/local/bin", env["PATH"]);
        Assert.Equal("/h", env["HOME"]);
        var none = new Dictionary<string, string?> { ["HOME"] = "/h" };
        CliLookup.ExtendChildPath(none, "gh", f.Host);
        Assert.False(none.ContainsKey("PATH"));
    }

    [Fact]
    public void StartNameIsTheFoundFileOnMacAndTheNameOnWindows()
    {
        var f = new Fake { Files = ["/opt/homebrew/bin/gh"] };
        Assert.Equal("/opt/homebrew/bin/gh", CliLookup.StartName("gh", f.Host));
        Assert.Equal("nosuch", CliLookup.StartName("nosuch", f.Host));
        Assert.Equal("gh", CliLookup.StartName("gh", f.Host with { Os = CliLookupOs.Windows }));
    }

    [Theory]
    [InlineData(@"C:\t\gh.exe", true)]
    [InlineData("c:/t/gh.exe", true)]
    [InlineData(@"C:\", true)]
    [InlineData(@"\\server\share\gh.exe", true)]
    [InlineData("//server/share/gh.exe", true)]
    [InlineData(@"\\?\C:\t\gh.exe", true)]
    [InlineData("C:gh.exe", false)]
    [InlineData(@"\t\gh.exe", false)]
    [InlineData("/t/gh.exe", false)]
    [InlineData(@"t\gh.exe", false)]
    [InlineData("gh.exe", false)]
    [InlineData("C:", false)]
    [InlineData(@"1:\gh.exe", false)]
    [InlineData("", false)]
    [InlineData(@"\", false)]
    public void WindowsFullPathRulesGiveTheSameAnswerOnEveryOs(string path, bool expected) =>
        Assert.Equal(expected, CliLookup.IsFullWindowsPath(path));

    [Theory]
    [InlineData(@"C:\b", "az.cmd", @"C:\b\az.cmd")]
    [InlineData(@"C:\b\", "az.cmd", @"C:\b\az.cmd")]
    [InlineData("C:/b/", "az.cmd", "C:/b/az.cmd")]
    [InlineData(@"C:\b", @"\az.cmd", @"\az.cmd")]
    [InlineData(@"C:\b", "D:az.cmd", "D:az.cmd")]
    [InlineData("", "az.cmd", "az.cmd")]
    [InlineData("rel", "az.cmd", @"rel\az.cmd")]
    public void WindowsJoinRulesGiveTheSameAnswerOnEveryOs(string folder, string name, string expected) =>
        Assert.Equal(expected, CliLookup.CombineWindows(folder, name));

    [Fact]
    public void WindowsRulesMatchThePathFunctionsOnWindows()
    {
        if (!OperatingSystem.IsWindows()) return;
        string[] paths = [@"C:\t\gh.exe", "c:/t/gh.exe", @"C:\", @"\\s\x\gh.exe", "//s/x/gh.exe", @"\\?\C:\t", "C:gh.exe", @"\t\gh.exe", "/t/gh.exe", @"t\gh.exe", "gh.exe", "C:", @"1:\x", "", @"\", "/", "ab", "C:/"];
        foreach (var p in paths) Assert.Equal(Path.IsPathFullyQualified(p), CliLookup.IsFullWindowsPath(p));
        string[] folders = [@"C:\b", @"C:\b\", "C:/b/", "", "rel", "C:", @"\\s\x"];
        string[] names = ["az.cmd", @"\az.cmd", "/az.cmd", "D:az.cmd", @"sub\az.cmd"];
        foreach (var d in folders)
            foreach (var n in names) Assert.Equal(Path.Combine(d, n), CliLookup.CombineWindows(d, n));
    }
}