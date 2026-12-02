using Yawble.Core.Launch;
using Xunit;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// /usr/local/lib/node_modules against links, with a disk that answers like production.
/// realPath goes through <see cref="HostTools.LinkedPath"/> over a realpath(3) fake: a link in ANY component is followed,
/// relative targets, "." and ".." are resolved, and a loop, a dangling link or a missing path gives null (as
/// UnixRealPath.Resolve does), not an exception or the unresolved target. Folders are seen like Directory.Exists (after
/// links). Fakes only: no real disk is read.
/// </summary>
public sealed class LinuxUsrLocalRealPathVerifyTests
{
    private const string Home = "/home/a";
    private const string App = Home + "/.local/share/yawble";
    private const string Node = "/usr/local/bin/node";

    private sealed class Disk
    {
        public Dictionary<string, string> Links { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, Version> Nodes { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Folders { get; } = new(StringComparer.Ordinal) { "/" };

        public Disk Link(string path, string target) { Links[path] = target; return this; }
        public Disk Folder(string path) { Folders.Add(path); return this; }
        public Disk NodeAt(string path) { Nodes[path] = Version.Parse("22.11.0"); return this; }

        private bool IsThere(string path) =>
            Folders.Contains(path) || Nodes.ContainsKey(path) ||
            Folders.Concat(Nodes.Keys).Concat(Links.Keys).Any(p => p.StartsWith(path + "/", StringComparison.Ordinal));

        private bool IsFolder(string path) =>
            Folders.Contains(path) || Folders.Concat(Nodes.Keys).Concat(Links.Keys).Any(p => p.StartsWith(path + "/", StringComparison.Ordinal));

        /// <summary>realpath(3): null for a loop (ELOOP after 40 links), a dangling link or a missing component.</summary>
        public string? Resolve(string path)
        {
            if (!path.StartsWith('/')) return null;
            var parts = new LinkedList<string>(path.Split('/', StringSplitOptions.RemoveEmptyEntries));
            var done = new List<string>();
            var hops = 0;
            while (parts.Count > 0)
            {
                var part = parts.First!.Value;
                parts.RemoveFirst();
                if (part == ".") continue;
                if (part == "..") { if (done.Count > 0) done.RemoveAt(done.Count - 1); continue; }
                var next = "/" + string.Join('/', done.Append(part));
                if (Links.TryGetValue(next, out var target))
                {
                    if (++hops > 40) return null;
                    if (target.StartsWith('/')) done.Clear();
                    foreach (var t in target.Split('/', StringSplitOptions.RemoveEmptyEntries).Reverse()) parts.AddFirst(t);
                    continue;
                }
                if (!IsThere(next)) return null;
                done.Add(part);
            }
            return "/" + string.Join('/', done);
        }

        public string? RealPath(string path) => HostTools.LinkedPath(path, Resolve, windows: false);

        public HostToolSet Detect(string app = App) =>
            HostTools.DetectLinuxTools(app, ["/usr/local/bin", "/usr/bin", "/bin"], Home,
                p => Resolve(p) is { } r && Nodes.ContainsKey(r), RealPath,
                p => Resolve(p) is { } r ? Nodes.GetValueOrDefault(r) : null,
                f => Resolve(f) is { } r && IsFolder(r) && !Nodes.ContainsKey(r));
    }

    private static Disk RealNode() => new Disk().NodeAt(Node).Folder("/usr/local/lib").Folder(Home).Folder(App).Folder("/opt");

    /// <summary>Each grant is its own real path, and none is the root, the home or above it, /usr/local or /usr/local/lib, or in the app's root.</summary>
    private static void AssertGrantsByRealPath(Disk disk, HostToolSet set, string app = App)
    {
        foreach (var g in set.ReadOnly.Concat(set.PathFolders))
        {
            var real = disk.Resolve(g);
            Assert.Equal(g, real);
            Assert.NotEqual("/", real);
            Assert.False((Home + "/").StartsWith(real + "/", StringComparison.Ordinal), $"'{g}' is the home or above it");
            Assert.DoesNotContain(real, new[] { "/usr/local", "/usr/local/lib", "/usr/local/bin", "/home", "/opt", Home + "/.local" });
            Assert.False((real + "/").StartsWith(app + "/", StringComparison.Ordinal) || (app + "/").StartsWith(real + "/", StringComparison.Ordinal),
                $"'{g}' is in or above the app's root");
        }
    }

    [Theory]
    [InlineData(Home)]
    [InlineData("/")]
    [InlineData("/home")]
    [InlineData(App)]
    [InlineData("/usr/local")]
    [InlineData("/usr/local/lib")]
    [InlineData("/usr/local/bin")]
    [InlineData(Home + "/.local")]
    [InlineData("/opt")]
    [InlineData("/usr/local/share")]          // one level inside /usr/local: a folder of programs
    [InlineData("..")]                        // relative: /usr/local
    [InlineData(".")]                         // relative: /usr/local/lib
    [InlineData("../..")]                     // /usr
    [InlineData("../../..")]                  // /
    [InlineData("../../../home/a")]           // the home, relative
    [InlineData("/usr/local/./lib/../")]      // /usr/local, not normalized
    [InlineData("/usr/local/lib/../../local/lib")]
    [InlineData("/usr/local/share/../../../home")]
    [InlineData("//home//a//")]
    [InlineData("/home/a/.local/share/yawble/teams")] // inside the app's root
    [InlineData("/home/a/projects")]          // inside the home, outside /usr/local
    public void NodeModulesLinkedOutOrToABroadFolder_GrantsOnlyTheProgram(string target)
    {
        var disk = RealNode().Folder("/usr/local/share").Folder("/home/a/projects").Folder(App + "/teams")
            .Link("/usr/local/lib/node_modules", target);
        var set = disk.Detect();
        Assert.Equal([Node], set.ReadOnly);
        Assert.Empty(set.PathFolders);
        AssertGrantsByRealPath(disk, set);
    }

    [Theory]
    [InlineData("/usr/local/lib/node_modules")]   // itself
    [InlineData("node_modules")]                  // itself, relative
    [InlineData("./node_modules/../node_modules")]
    public void NodeModulesLinkedToItself_GrantsOnlyTheProgram(string target)
    {
        var disk = RealNode().Link("/usr/local/lib/node_modules", target);
        Assert.Null(disk.Resolve("/usr/local/lib/node_modules"));
        var set = disk.Detect();
        Assert.Equal([Node], set.ReadOnly);
    }

    [Fact]
    public void NodeModulesInATwoLinkLoopThroughAParent_GrantsOnlyTheProgram()
    {
        var disk = RealNode().Link("/usr/local/lib/node_modules", "/usr/local/x/m").Link("/usr/local/x", "/usr/local/lib/node_modules");
        Assert.Null(disk.Resolve("/usr/local/lib/node_modules"));
        Assert.Equal([Node], disk.Detect().ReadOnly);
    }

    [Theory]
    [InlineData("/gone/node_modules")]
    [InlineData("../missing")]
    [InlineData("/usr/local/share/missing")]   // would be inside /usr/local, but is not there
    public void NodeModulesDangling_GrantsOnlyTheProgram(string target)
    {
        var disk = RealNode().Folder("/usr/local/share").Link("/usr/local/lib/node_modules", target);
        Assert.Null(disk.Resolve("/usr/local/lib/node_modules"));
        Assert.Equal([Node], disk.Detect().ReadOnly);
    }

    [Theory]
    [InlineData("/home")]
    [InlineData(Home)]
    [InlineData("/")]
    [InlineData("..")]              // /usr/local/lib -> /usr/local: node_modules is /usr/local/node_modules, one level
    [InlineData("../..")]           // /usr: /usr/node_modules
    [InlineData("/opt/lib")]
    [InlineData("../../../home/a")]
    public void ALinkedLibParent_NeverGrantsItsNodeModules(string target)
    {
        var disk = new Disk().NodeAt(Node).Folder(Home).Folder("/opt/lib").Link("/usr/local/lib", target);
        var real = disk.Resolve("/usr/local");
        var lib = disk.Resolve("/usr/local/lib")!;
        disk.Folder((lib == "/" ? "" : lib) + "/node_modules");
        Assert.Equal("/usr/local", real);
        var set = disk.Detect();
        Assert.Equal([Node], set.ReadOnly);
        AssertGrantsByRealPath(disk, set);
    }

    [Theory]
    [InlineData("/usr/local/share/node/node_modules")]
    [InlineData("../share/node/node_modules")]
    [InlineData("/usr/local/lib/../share/node/node_modules")]
    public void NodeModulesLinkedDeeperInsideUsrLocal_IsGrantedByItsRealPath(string target)
    {
        var disk = RealNode().Folder("/usr/local/share/node/node_modules").Link("/usr/local/lib/node_modules", target);
        var set = disk.Detect();
        Assert.Equal([Node, "/usr/local/share/node/node_modules"], set.ReadOnly);
        AssertGrantsByRealPath(disk, set);
    }

    [Fact]
    public void ALibParentLinkedDeeperInsideUsrLocal_IsGrantedByItsRealPath()
    {
        var disk = new Disk().NodeAt(Node).Folder("/usr/local/share/lib/node_modules").Link("/usr/local/lib", "/usr/local/share/lib");
        var set = disk.Detect();
        Assert.Equal([Node, "/usr/local/share/lib/node_modules"], set.ReadOnly);
        AssertGrantsByRealPath(disk, set);
    }

    [Theory]
    [InlineData(Home + "/m")]
    [InlineData("/")]
    [InlineData("/home")]
    public void AChainThroughAnotherLinkInsideUsrLocal_IsJudgedWhereItEnds(string end)
    {
        var disk = RealNode().Folder(Home + "/m").Link("/usr/local/x", end).Link("/usr/local/lib/node_modules", "/usr/local/x");
        var set = disk.Detect();
        Assert.Equal([Node], set.ReadOnly);
        AssertGrantsByRealPath(disk, set);
    }

    [Fact]
    public void ARealFolder_IsStillGranted()
    {
        var disk = RealNode().Folder("/usr/local/lib/node_modules");
        var set = disk.Detect();
        Assert.Equal([Node, "/usr/local/lib/node_modules"], set.ReadOnly);
        Assert.Empty(set.PathFolders);
        AssertGrantsByRealPath(disk, set);
    }

    [Fact]
    public void NoNodeModulesFolder_GrantsOnlyTheProgram() =>
        Assert.Equal([Node], RealNode().Detect().ReadOnly);

    [Theory]
    [InlineData("/usr/local/lib/node_modules")]        // the app's root is the modules folder itself
    [InlineData("/usr/local/lib/node_modules/yawble")] // the modules folder holds the app's root
    [InlineData("/usr/local/share/yawble")]            // a link to the app's root, inside /usr/local
    public void TheAppsRootInsideUsrLocal_IsNeverGranted(string app)
    {
        var disk = new Disk().NodeAt(Node).Folder(app).Folder("/usr/local/lib/node_modules");
        if (app == "/usr/local/share/yawble") disk.Folders.Remove("/usr/local/lib/node_modules");
        if (app == "/usr/local/share/yawble") disk.Link("/usr/local/lib/node_modules", app);
        var set = disk.Detect(app);
        Assert.Equal([Node], set.ReadOnly);
        AssertGrantsByRealPath(disk, set, app);
    }

    [Fact]
    public void UsrLocalItselfLinkedElsewhere_ModulesGrantedByTheirRealPath()
    {
        var disk = new Disk().NodeAt("/data/local/bin/node").Folder("/data/local/lib/node_modules").Link("/usr/local", "/data/local");
        var set = disk.Detect();
        Assert.DoesNotContain("/data/local", set.ReadOnly);
        Assert.DoesNotContain("/usr/local/lib/node_modules", set.ReadOnly);
        AssertGrantsByRealPath(disk, set);
    }
}
