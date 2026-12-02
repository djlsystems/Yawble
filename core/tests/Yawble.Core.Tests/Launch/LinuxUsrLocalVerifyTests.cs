using Yawble.Core.Launch;
using Xunit;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// Linux: a Node.js in /usr/local/bin, which every run's PATH has but no sandbox mounts, against links. The fake disk
/// resolves like realpath(3): a link in ANY component of a path is followed, and a grant is judged by where it really
/// goes, as the sandbox's bind mount follows it. Fakes only: no real disk is read.
/// </summary>
public sealed class LinuxUsrLocalVerifyTests
{
    private const string Home = "/home/a";
    private const string App = Home + "/.local/share/yawble";

    private sealed class Disk
    {
        public Dictionary<string, string> Links { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, Version> Nodes { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Folders { get; } = new(StringComparer.Ordinal);
        public List<string> Asked { get; } = [];

        public Disk Node(string path, string version) { Nodes[path] = Version.Parse(version); return this; }
        public Disk Link(string path, string target) { Links[path] = target; return this; }
        public Disk Folder(string path) { Folders.Add(path); return this; }

        /// <summary>realpath(3): every component's link followed, up to 40 hops.</summary>
        public string Real(string path)
        {
            var parts = new Queue<string>(path.Split('/', StringSplitOptions.RemoveEmptyEntries));
            var done = "";
            var hops = 0;
            while (parts.Count > 0)
            {
                var next = done + "/" + parts.Dequeue();
                if (Links.TryGetValue(next, out var target))
                {
                    if (++hops > 40) throw new IOException("too many links");
                    var rest = parts.ToList();
                    parts = new Queue<string>(target.Split('/', StringSplitOptions.RemoveEmptyEntries).Concat(rest));
                    done = target.StartsWith('/') ? "" : done;
                    continue;
                }
                done = next;
            }
            return done.Length == 0 ? "/" : done;
        }

        public bool Exists(string path) => Nodes.ContainsKey(Real(path)) || Folders.Contains(Real(path));

        public HostToolSet Detect(params string[] folders) =>
            HostTools.DetectLinuxTools(App, folders.Length == 0 ? ["/usr/local/bin", "/usr/bin", "/bin"] : folders, Home,
                Exists, p => Real(p), p => { Asked.Add(p); return Nodes.GetValueOrDefault(Real(p)); }, f => Folders.Contains(Real(f)));
    }

    /// <summary>No grant, as the sandbox would bind it (after links), is the root, the home or above it, or holds /usr/local whole.</summary>
    private static void AssertNoBroadGrant(Disk disk, HostToolSet set)
    {
        foreach (var g in set.ReadOnly.Concat(set.PathFolders))
        {
            var real = disk.Real(g);
            Assert.NotEqual("/", real);
            Assert.False((Home + "/").StartsWith(real.TrimEnd('/') + "/", StringComparison.Ordinal), $"'{g}' is really '{real}', the home or above it");
            Assert.NotEqual("/usr/local", g);
            Assert.NotEqual("/usr/local", real);
            Assert.False(real.StartsWith(App, StringComparison.Ordinal), $"'{g}' is really '{real}', in the app's root");
        }
    }

    [Fact]
    public void ARealUsrLocalNode_GrantsOnlyThatFileAndItsNodeModules()
    {
        var disk = new Disk().Node("/usr/local/bin/node", "22.11.0").Folder("/usr/local/lib/node_modules").Folder("/usr/local/lib");
        var set = disk.Detect();
        Assert.Empty(set.PathFolders);
        Assert.Equal(["/usr/local/bin/node", "/usr/local/lib/node_modules"], set.ReadOnly);
        AssertNoBroadGrant(disk, set);
    }

    [Theory]
    [InlineData("/usr/local/bin/node-22")]
    [InlineData("/usr/local/bin/nodejs")]
    [InlineData("/usr/local/bin/volta-shim")]
    [InlineData("/opt/other/bin/program")]
    public void ANodeLinkToADifferentlyNamedProgram_IsSkipped(string target)
    {
        var disk = new Disk().Link("/usr/local/bin/node", target).Node(target, "22.11.0").Folder("/usr/local/lib/node_modules");
        var set = disk.Detect("/usr/local/bin");
        Assert.Empty(set.ReadOnly);
        Assert.Empty(set.PathFolders);
    }

    [Fact]
    public void UsrLocalLinkedToTheRoot_GrantsNothing_ItsNodeIsTheSystemOne()
    {
        var disk = new Disk().Link("/usr/local", "/").Node("/bin/node", "22.11.0").Folder("/lib/node_modules");
        var set = disk.Detect();
        Assert.Empty(set.ReadOnly);
        Assert.Empty(set.PathFolders);
    }

    [Fact]
    public void UsrLocalLinkedToTheHome_NeverGrantsTheHome()
    {
        var disk = new Disk().Link("/usr/local", Home).Node(Home + "/bin/node", "22.11.0").Folder(Home + "/lib/node_modules").Folder(Home);
        var set = disk.Detect();
        AssertNoBroadGrant(disk, set);
        Assert.DoesNotContain(Home, set.ReadOnly);
    }

    [Fact]
    public void UsrLocalBinLinkedToTheHome_NeverGrantsTheHome()
    {
        var disk = new Disk().Link("/usr/local/bin", Home).Node(Home + "/node", "22.11.0").Folder(Home);
        var set = disk.Detect();
        AssertNoBroadGrant(disk, set);
    }

    [Fact]
    public void UsrLocalLinkedElsewhere_GrantsTheProgramAndModules_NotThatFolderWhole()
    {
        var disk = new Disk().Link("/usr/local", "/data/local").Node("/data/local/bin/node", "22.11.0").Folder("/data/local/lib/node_modules");
        var set = disk.Detect();
        Assert.DoesNotContain("/data/local", set.ReadOnly);
        AssertNoBroadGrant(disk, set);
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
    public void NodeModulesLinkedToTheHomeOrTheRoot_IsNeverGranted(string target)
    {
        // A real /usr/local/bin/node, but /usr/local/lib/node_modules is a link: the grant is bound where it really goes.
        var disk = new Disk().Node("/usr/local/bin/node", "22.11.0").Link("/usr/local/lib/node_modules", target).Folder(target);
        var set = disk.Detect();
        AssertNoBroadGrant(disk, set);
        Assert.Equal(["/usr/local/bin/node"], set.ReadOnly);
        Assert.Empty(set.PathFolders);
    }

    [Fact]
    public void NodeModulesInALinkLoop_IsNotGranted_TheProgramStillIs()
    {
        var disk = new Disk().Node("/usr/local/bin/node", "22.11.0")
            .Link("/usr/local/lib/node_modules", "/usr/local/lib/other").Link("/usr/local/lib/other", "/usr/local/lib/node_modules");
        Assert.Throws<IOException>(() => disk.Real("/usr/local/lib/node_modules"));
        var set = disk.Detect();
        Assert.Equal(["/usr/local/bin/node"], set.ReadOnly);
    }

    [Fact]
    public void NodeModulesLinkedToNothing_IsNotGranted()
    {
        var disk = new Disk().Node("/usr/local/bin/node", "22.11.0").Link("/usr/local/lib/node_modules", "/gone/node_modules");
        var set = disk.Detect();
        Assert.Equal(["/usr/local/bin/node"], set.ReadOnly);
    }

    [Theory]
    [InlineData("/home")]
    [InlineData(Home)]
    [InlineData("/")]
    [InlineData("/data/lib")]
    public void NodeModulesUnderALinkedLib_IsNotGranted(string target)
    {
        // /usr/local/lib itself is the link: /usr/local/lib/node_modules is really <target>/node_modules, outside /usr/local.
        var disk = new Disk().Node("/usr/local/bin/node", "22.11.0").Link("/usr/local/lib", target)
            .Folder((target == "/" ? "" : target) + "/node_modules");
        var set = disk.Detect();
        AssertNoBroadGrant(disk, set);
        Assert.Equal(["/usr/local/bin/node"], set.ReadOnly);
    }

    [Fact]
    public void NodeModulesLinkedDeeperInsideUsrLocal_IsGrantedByItsRealPath()
    {
        var disk = new Disk().Node("/usr/local/bin/node", "22.11.0")
            .Link("/usr/local/lib/node_modules", "/usr/local/share/node/node_modules").Folder("/usr/local/share/node/node_modules");
        var set = disk.Detect();
        Assert.Equal(["/usr/local/bin/node", "/usr/local/share/node/node_modules"], set.ReadOnly);
        AssertNoBroadGrant(disk, set);
    }

    [Fact]
    public void LinuxSandboxReads_IsOnlyUsrBinAndBin() =>
        Assert.Equal(["/usr/bin", "/bin"], HostTools.LinuxSandboxReads);
}
