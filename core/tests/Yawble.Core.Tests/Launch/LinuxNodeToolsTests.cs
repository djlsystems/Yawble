using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Scripts;
using Yawble.Core.Tests.Policy;
using Xunit;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// Linux: a script's Node.js installed for the person alone (~/.local/node, nvm, Volta, fnm) is found when no system one
/// is 22 or later, put on the run's PATH at its real bin folder, and granted read-only as exactly its own prefix, never
/// the home, ~/.local, ~/.nvm, the root or the app's root. Fake disks and fake <c>node --version</c> answers only: no real
/// home is read and no program is started.
/// </summary>
public sealed class LinuxNodeToolsTests
{
    private const string Home = "/home/a";
    private const string App = Home + "/.local/share/yawble";

    /// <summary>A fake home: which programs are there, where each link goes, which version each real node says.</summary>
    private sealed class Disk
    {
        public Dictionary<string, string?> Files { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, Version> Versions { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string[]> Children { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Folders { get; } = new(StringComparer.Ordinal);
        public List<string> Asked { get; } = [];

        /// <summary>A real node program of <paramref name="version"/>.</summary>
        public Disk Node(string path, string version)
        {
            Files[path] = null;
            Versions[path] = Version.Parse(version);
            return this;
        }

        public Disk Link(string path, string target)
        {
            Files[path] = target;
            return this;
        }

        public IReadOnlyList<string> Candidates(string? pathVariable = "/usr/bin:/bin", string? fnmDir = null) =>
            HostTools.LinuxNodeFolders(Home, pathVariable, fnmDir, f => Children.TryGetValue(f, out var c) ? c : []);

        public HostToolSet Detect(string? pathVariable = "/usr/bin:/bin", string? fnmDir = null) =>
            HostTools.DetectLinuxTools(App, Candidates(pathVariable, fnmDir), Home, Files.ContainsKey, p => Files.GetValueOrDefault(p),
                p => { Asked.Add(p); return Versions.GetValueOrDefault(p); }, Folders.Contains);
    }

    [Fact]
    public void ALocalNodeFolder_IsOnPathAtItsBinFolder_AndGrantedExactlyThatFolder()
    {
        var found = new Disk().Node(Home + "/.local/node/bin/node", "22.11.0").Detect();

        Assert.Equal([Home + "/.local/node/bin"], found.PathFolders);
        Assert.Equal([Home + "/.local/node"], found.ReadOnly);
        AssertNothingBroad(found.ReadOnly);
    }

    [Fact]
    public void ALinkInLocalBin_IsFollowed_AndTheRealPrefixIsGranted()
    {
        var found = new Disk().Link(Home + "/.local/bin/node", Home + "/.local/node/bin/node")
            .Node(Home + "/.local/node/bin/node", "22.11.0").Detect();

        Assert.Equal([Home + "/.local/node/bin"], found.PathFolders);
        Assert.Equal([Home + "/.local/node"], found.ReadOnly);
        AssertNothingBroad(found.ReadOnly);
    }

    [Fact]
    public void NvmWithTwoVersions_TheNewestIsLookedAtFirst_AndOnlyItsVersionFolderIsGranted()
    {
        var disk = new Disk().Node(Home + "/.nvm/versions/node/v20.18.1/bin/node", "20.18.1")
            .Node(Home + "/.nvm/versions/node/v22.11.0/bin/node", "22.11.0")
            .Node(Home + "/.nvm/versions/node/v22.2.0/bin/node", "22.2.0");
        disk.Children[Home + "/.nvm/versions/node"] = ["v20.18.1", "v22.2.0", "v22.11.0"];

        var found = disk.Detect();

        Assert.Equal([Home + "/.nvm/versions/node/v22.11.0/bin"], found.PathFolders);
        Assert.Equal([Home + "/.nvm/versions/node/v22.11.0"], found.ReadOnly);
        AssertNothingBroad(found.ReadOnly);
        var nvm = disk.Candidates().Where(c => c.Contains("/.nvm/", StringComparison.Ordinal)).ToList();
        Assert.Equal([Home + "/.nvm/versions/node/v22.11.0/bin", Home + "/.nvm/versions/node/v22.2.0/bin", Home + "/.nvm/versions/node/v20.18.1/bin"], nvm);
    }

    [Fact]
    public void TheCandidateFolders_AreTheSystemOnes_ThenTheCoresPath_ThenThePerUserInstalls_InOrder()
    {
        var disk = new Disk();
        disk.Children[Home + "/.nvm/versions/node"] = ["v22.11.0"];
        disk.Children[Home + "/.volta/tools/image/node"] = ["22.12.0", "20.1.0"];
        disk.Children["/data/fnm/node-versions"] = ["v22.5.0"];
        disk.Children[Home + "/.local/share/fnm/node-versions"] = ["v23.0.0", "v22.1.0"];

        Assert.Equal(
        [
            "/usr/local/bin", "/usr/bin", "/bin",
            "/opt/node/bin", Home + "/bin",
            Home + "/.local/bin", Home + "/.local/node/bin",
            Home + "/.nvm/versions/node/v22.11.0/bin",
            Home + "/.volta/bin", Home + "/.volta/tools/image/node/22.12.0/bin", Home + "/.volta/tools/image/node/20.1.0/bin",
            "/data/fnm/node-versions/v22.5.0/installation/bin",
            Home + "/.local/share/fnm/node-versions/v23.0.0/installation/bin", Home + "/.local/share/fnm/node-versions/v22.1.0/installation/bin",
        ], disk.Candidates("/usr/bin:/opt/node/bin/:relative/bin:" + Home + "/bin:/bin", "/data/fnm/"));
    }

    [Fact]
    public void ANode20_IsTheOneFound_WhenThereIsNoNewer_SoTheLaunchSaysItIsTooOld()
    {
        var found = new Disk().Node(Home + "/.local/node/bin/node", "20.18.1").Detect();

        Assert.Equal([Home + "/.local/node/bin"], found.PathFolders);
        Assert.Equal([Home + "/.local/node"], found.ReadOnly);
        var old = new NodeProgram(p => p == Home + "/.local/node/bin/node", _ => new Version(20, 18, 1)).Find(TargetOs.Linux, found.PathFolders);
        Assert.Equal(new NodeFound(Home + "/.local/node/bin/node", new Version(20, 18, 1)), old);
        Assert.True(old!.Version < NodeProgram.Minimum);
        Assert.Equal($"Scripts need Node.js 22 or later; this computer has 20.18.1. Get a newer one from {NodeProgram.DownloadUrl}", NodeProgram.TooOldMessage(old.Version));
    }

    [Fact]
    public void ASystemNode20_GivesWayToAHomeNode22()
    {
        var found = new Disk().Node("/usr/bin/node", "20.18.1").Node(Home + "/.local/node/bin/node", "22.11.0").Detect();

        Assert.Equal([Home + "/.local/node/bin"], found.PathFolders);
        Assert.Equal([Home + "/.local/node"], found.ReadOnly);
        var node = new NodeProgram(p => p is "/usr/bin/node" or Home + "/.local/node/bin/node",
            p => p == "/usr/bin/node" ? new Version(20, 18, 1) : new Version(22, 11, 0)).Find(TargetOs.Linux, found.PathFolders);
        Assert.Equal(Home + "/.local/node/bin/node", node!.Path);
    }

    [Fact]
    public void ASystemNode22_IsPreferredOverAHomeOne_WithNoGrantAndNothingOnPath()
    {
        var disk = new Disk().Node("/usr/bin/node", "22.3.0").Node(Home + "/.local/node/bin/node", "24.0.0");

        var found = disk.Detect();

        Assert.Empty(found.PathFolders);
        Assert.Empty(found.ReadOnly);
        Assert.Equal(["/usr/bin/node"], disk.Asked); // the home one is never even asked
        var node = new NodeProgram(p => p == "/usr/bin/node", _ => new Version(22, 3, 0)).Find(TargetOs.Linux, found.PathFolders);
        Assert.Equal("/usr/bin/node", node!.Path);
    }

    [Fact]
    public void AnOldSystemNodeWithNothingNewer_GrantsNothing_AndIsTheOneTheLaunchRefuses()
    {
        var found = new Disk().Node("/usr/bin/node", "20.18.1").Detect();
        Assert.Empty(found.PathFolders);
        Assert.Empty(found.ReadOnly);
    }

    [Fact]
    public void AHomeLinkToTheSystemNode_GrantsNothing()
    {
        // Only the link is on the fake disk, so it is the home folder's link that is followed to /bin/node.
        var disk = new Disk().Link(Home + "/.local/bin/node", "/bin/node");
        disk.Versions["/bin/node"] = new Version(22, 3, 0);

        var found = disk.Detect("");

        Assert.Equal(["/bin/node"], disk.Asked);
        Assert.Empty(found.PathFolders);
        Assert.Empty(found.ReadOnly);
    }

    [Fact]
    public void VoltasShim_IsSkipped_AndItsRealNodeVersionFolderIsGranted()
    {
        var disk = new Disk().Link(Home + "/.volta/bin/node", Home + "/.volta/bin/volta-shim")
            .Node(Home + "/.volta/bin/volta-shim", "22.0.0") // would answer for node: never used, it is not node itself
            .Node(Home + "/.volta/tools/image/node/22.12.0/bin/node", "22.12.0");
        disk.Children[Home + "/.volta/tools/image/node"] = ["22.12.0"];

        var found = disk.Detect();

        Assert.Equal([Home + "/.volta/tools/image/node/22.12.0/bin"], found.PathFolders);
        Assert.Equal([Home + "/.volta/tools/image/node/22.12.0"], found.ReadOnly);
        Assert.DoesNotContain(Home + "/.volta/bin/volta-shim", disk.Asked);
    }

    [Fact]
    public void ASystemFolderLinkIntoNvm_IsGrantedItsVersionFolder_AndItsRealBinIsOnPath()
    {
        var disk = new Disk().Link("/usr/local/bin/node", Home + "/.nvm/versions/node/v22.11.0/bin/node")
            .Node(Home + "/.nvm/versions/node/v22.11.0/bin/node", "22.11.0");

        var found = disk.Detect("");

        Assert.Equal([Home + "/.nvm/versions/node/v22.11.0/bin"], found.PathFolders);
        Assert.Equal([Home + "/.nvm/versions/node/v22.11.0"], found.ReadOnly);
        Assert.Equal([Home + "/.nvm/versions/node/v22.11.0/bin/node"], disk.Asked);
        AssertNothingBroad(found.ReadOnly);
    }

    [Fact]
    public void ASystemFolderLinkIntoLocal_IsGrantedTheProgramAndItsNodeModules()
    {
        var disk = new Disk().Link("/usr/local/bin/node", Home + "/.local/bin/node").Node(Home + "/.local/bin/node", "22.11.0");
        disk.Folders.Add(Home + "/.local/lib/node_modules");

        var found = disk.Detect("");

        Assert.Equal([Home + "/.local/bin"], found.PathFolders);
        Assert.Equal([Home + "/.local/bin/node", Home + "/.local/lib/node_modules"], found.ReadOnly);
        AssertNothingBroad(found.ReadOnly);
    }

    [Theory]
    [InlineData("/usr/bin/nodejs")] // Debian: /usr/bin/node -> /etc/alternatives/node -> /usr/bin/nodejs
    [InlineData("/usr/bin/node-22")] // Fedora-style versioned program
    [InlineData("/usr/bin/node22")]
    public void ASystemNodeLinkToADifferentlyNamedNode_IsSystem_WithNoGrantAndNothingOnPath(string real)
    {
        var disk = new Disk().Link("/usr/bin/node", real).Node(real, "22.3.0").Node(Home + "/.local/node/bin/node", "24.0.0");

        var found = disk.Detect();

        Assert.Empty(found.PathFolders);
        Assert.Empty(found.ReadOnly);
        Assert.Equal([real], disk.Asked); // the home one is never even asked
    }

    [Fact]
    public void AHomeLinkToNodejs_IsSkipped_AsNothingCalledNodeWouldBeOnPath()
    {
        var disk = new Disk().Link(Home + "/.local/bin/node", "/usr/bin/nodejs").Node(Home + "/.local/node/bin/node", "22.11.0");
        disk.Versions["/usr/bin/nodejs"] = new Version(22, 3, 0);

        var found = disk.Detect("");

        Assert.Equal([Home + "/.local/node/bin"], found.PathFolders);
        Assert.Equal([Home + "/.local/node"], found.ReadOnly);
        Assert.DoesNotContain("/usr/bin/nodejs", disk.Asked);
    }

    [Theory]
    [InlineData("/usr/bin/snap")] // snap's node is a link to snap itself
    [InlineData(Home + "/.volta/bin/volta-shim")]
    [InlineData("/usr/bin/nodeenv")]
    [InlineData("/usr/bin/node-")]
    public void ASystemNodeLinkToAShim_IsSkipped(string shim)
    {
        var disk = new Disk().Link("/usr/bin/node", shim).Node(shim, "22.0.0") // would answer for node: never used
            .Node(Home + "/.local/node/bin/node", "22.11.0");

        var found = disk.Detect();

        Assert.Equal([Home + "/.local/node/bin"], found.PathFolders);
        Assert.Equal([Home + "/.local/node"], found.ReadOnly);
        Assert.DoesNotContain(shim, disk.Asked);
    }

    // ---- /usr/local/bin is on every run's PATH, but no sandbox mounts /usr/local: its node is granted.

    [Fact]
    public void ANodeInUsrLocalBin_IsGrantedAsTheProgramFileAndItsNodeModules_NeverUsrLocal_NothingOnPath()
    {
        var disk = new Disk().Node("/usr/local/bin/node", "22.11.0").Node(Home + "/.local/node/bin/node", "24.0.0");
        disk.Folders.Add("/usr/local/lib/node_modules");

        var found = disk.Detect();

        Assert.Empty(found.PathFolders); // /usr/local/bin is on the run's PATH already
        Assert.Equal(["/usr/local/bin/node", "/usr/local/lib/node_modules"], found.ReadOnly);
        Assert.Equal(["/usr/local/bin/node"], disk.Asked); // preferred over the home one, as the first system folder
        AssertNothingBroad(found.ReadOnly);
        Assert.DoesNotContain("/usr/local/bin", found.ReadOnly);
        Assert.DoesNotContain("/usr/local/lib", found.ReadOnly);
    }

    [Fact]
    public void ANodeInUsrLocalBin_WithoutNodeModules_IsGrantedTheProgramFileAlone()
    {
        var found = new Disk().Node("/usr/local/bin/node", "22.11.0").Detect();

        Assert.Empty(found.PathFolders);
        Assert.Equal(["/usr/local/bin/node"], found.ReadOnly);
    }

    [Fact]
    public void AUsrBinLinkToUsrLocalBinNode_IsGrantedTheRealProgram()
    {
        var disk = new Disk().Link("/usr/bin/node", "/usr/local/bin/node").Node("/usr/local/bin/node", "22.11.0");

        var found = disk.Detect();

        Assert.Empty(found.PathFolders);
        Assert.Equal(["/usr/local/bin/node"], found.ReadOnly);
    }

    [Theory]
    [InlineData("/usr/local/bin/node-22")] // a link in /usr/local/bin to a differently named node there
    [InlineData("/usr/bin/nodejs")] // a link in /usr/local/bin to the system's nodejs: no node by that name inside
    public void ALinkInUsrLocalBinToADifferentlyNamedNode_IsSkipped_AsTheLinkIsNotInTheSandbox(string real)
    {
        var disk = new Disk().Link("/usr/local/bin/node", real).Node(real, "22.3.0").Node(Home + "/.local/node/bin/node", "22.11.0");

        var found = disk.Detect("");

        Assert.Equal([Home + "/.local/node/bin"], found.PathFolders);
        Assert.Equal([Home + "/.local/node"], found.ReadOnly);
        Assert.DoesNotContain(real, disk.Asked);
    }

    [Fact]
    public void TheFoldersEverySandboxReads_AreTheRunPathWithoutUsrLocalBin()
    {
        Assert.Equal(["/usr/bin", "/bin"], HostTools.LinuxSandboxReads);
        Assert.Equal(HostTools.LinuxRunPath.Where(f => f != "/usr/local/bin"), HostTools.LinuxSandboxReads);
    }

    [Fact]
    public void AnFnmInstallationFromFnmDir_IsGrantedAsItsInstallationFolder()
    {
        var disk = new Disk().Node("/data/fnm/node-versions/v22.5.0/installation/bin/node", "22.5.0");
        disk.Children["/data/fnm/node-versions"] = ["v22.5.0"];

        var found = disk.Detect(fnmDir: "/data/fnm");

        Assert.Equal(["/data/fnm/node-versions/v22.5.0/installation/bin"], found.PathFolders);
        Assert.Equal(["/data/fnm/node-versions/v22.5.0/installation"], found.ReadOnly);
    }

    [Fact]
    public void ANodeUnpackedIntoLocal_IsGrantedAsTheProgramFileAndItsNodeModules_NeverLocalItself()
    {
        var disk = new Disk().Node(Home + "/.local/bin/node", "22.11.0");
        disk.Folders.Add(Home + "/.local/lib/node_modules");

        var found = disk.Detect();

        Assert.Equal([Home + "/.local/bin"], found.PathFolders);
        Assert.Equal([Home + "/.local/bin/node", Home + "/.local/lib/node_modules"], found.ReadOnly);
        AssertNothingBroad(found.ReadOnly);
    }

    [Theory]
    [InlineData(Home + "/bin/node", new[] { Home + "/bin/node" })] // the prefix is the home: only the file
    [InlineData("/opt/bin/node", new[] { "/opt/bin/node" })] // /opt holds more than this Node.js
    [InlineData(App + "/bin/node", new string[0])] // inside the app's root: never
    [InlineData("/home/bin/node", new[] { "/home/bin/node" })] // /home holds the home: only the file
    public void NoGrantIsTheHomeLocalTheRootOrTheAppsRoot(string program, string[] grants)
    {
        var dir = program[..program.LastIndexOf('/')];
        var found = new Disk().Node(program, "22.11.0").Detect(dir);

        Assert.Equal(grants, found.ReadOnly);
        string[] path = grants.Length == 0 ? [] : [dir];
        Assert.Equal(path, found.PathFolders);
        AssertNothingBroad(found.ReadOnly);
    }

    [Fact]
    public void NoNodeAnywhere_NothingForNode()
    {
        var found = new Disk().Detect();
        Assert.Empty(found.PathFolders);
        Assert.Empty(found.ReadOnly);
    }

    /// <summary>No grant is the home, anything holding it, ~/.local, ~/.nvm, the root, a system folder or the app's root.</summary>
    private static void AssertNothingBroad(IReadOnlyList<string> grants)
    {
        foreach (var broad in new[] { "/", "/home", Home, Home + "/.local", Home + "/.local/share", Home + "/.nvm", Home + "/.nvm/versions",
            Home + "/.nvm/versions/node", Home + "/.volta", "/usr", "/usr/local", "/opt", App })
            Assert.DoesNotContain(broad, grants);
        Assert.All(grants, g => Assert.False(Home.StartsWith(g + "/", StringComparison.Ordinal), g));
        Assert.All(grants, g => Assert.False(g.StartsWith(App + "/", StringComparison.Ordinal) || App.StartsWith(g + "/", StringComparison.Ordinal), g));
    }

    // ---- The version folders, read from a real (test temp) folder.

    [Fact]
    public void ChildFolders_ListsTheSubfolderNames_AndNothingForAMissingFolder()
    {
        var root = Directory.CreateTempSubdirectory("yawble-linux-node-").FullName;
        try
        {
            var versions = Path.Combine(root, ".nvm", "versions", "node");
            foreach (var v in new[] { "v20.18.1", "v22.11.0", "v22.2.0" }) Directory.CreateDirectory(Path.Combine(versions, v, "bin"));
            File.WriteAllText(Path.Combine(versions, "notes.txt"), "not a version");

            Assert.Equal(["v20.18.1", "v22.11.0", "v22.2.0"], HostTools.ChildFolders(versions).Order(StringComparer.Ordinal));
            Assert.Empty(HostTools.ChildFolders(Path.Combine(root, "missing")));
            var nvm = HostTools.LinuxNodeFolders("/home/a", null, null, f => f == "/home/a/.nvm/versions/node" ? HostTools.ChildFolders(versions) : [])
                .Where(c => c.Contains("/.nvm/", StringComparison.Ordinal));
            Assert.Equal(["/home/a/.nvm/versions/node/v22.11.0/bin", "/home/a/.nvm/versions/node/v22.2.0/bin", "/home/a/.nvm/versions/node/v20.18.1/bin"], nvm);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    // ---- The compiled request: the bin folder on PATH before the system folders, the grants exactly as detected.

    [Fact]
    public void ALocalNodesRequest_HasItsBinOnPath_AndExactlyTheDetectedGrants()
    {
        var run = PolicyFixtures.Run(TargetOs.Linux, CredentialMode.ClaudeGatewaySignIn);
        var home = run.Layout.Home;
        var tools = HostTools.DetectLinuxTools(run.Layout.AppDataRoot, [.. HostTools.LinuxRunPath, home + "/.local/node/bin"], home,
            p => p == home + "/.local/node/bin/node", _ => null, _ => new Version(22, 11, 0), _ => false);
        Assert.Equal([home + "/.local/node"], tools.ReadOnly);

        var withTools = run with { Layout = run.Layout with { HostToolFolders = tools.PathFolders, HostToolGrants = tools.ReadOnly } };
        var c = SandboxRequestCompiler.Compile(PolicyFixtures.Global, null, null, withTools);
        var env = c.Request["process"]!["env"]!.AsArray().Select(e => e!.GetValue<string>().Split('=', 2)).ToDictionary(p => p[0], p => p[1]);
        var path = env["PATH"].Split(':').ToList();
        List<string> Ro(System.Text.Json.Nodes.JsonObject r) => r["filesystem"]!["readonlyPaths"]!.AsArray().Select(e => e!.GetValue<string>()).ToList();
        var before = Ro(SandboxRequestCompiler.Compile(PolicyFixtures.Global, null, null, run).Request);

        Assert.True(path.IndexOf(home + "/.local/node/bin") >= 0 && path.IndexOf(home + "/.local/node/bin") < path.IndexOf("/usr/bin"));
        Assert.Equal([home + "/.local/node"], Ro(c.Request).Except(before).ToList());
        Assert.Empty(SandboxRequestInvariants.Check(c, withTools));
    }
}
