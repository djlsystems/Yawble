using Yawble.Core.Agents;
using Yawble.Core.Policy;
using Xunit;

namespace Yawble.Core.Tests.Agents;

/// <summary>
/// Where GitHub Copilot CLI is found on macOS and Linux, in which order, and exactly what a run is granted of each kind of
/// install: never a folder it shares with other programs. Fake hosts: no Copilot, gh or terminal is started.
/// </summary>
public class CopilotDetectionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Detection also looks for the sign-in: never in this computer's own store.
    public CopilotDetectionTests() => SignInCatalog.CopilotReader = new Yawble.Core.Credentials.NoCopilotSignInReader();

    private static Task<DetectedCli> Detect(FakeHost f)
    {
        f.VersionOutput = "GitHub Copilot CLI 1.0.73";
        return new CopilotDetector().DetectAsync(f.Host(), Ct);
    }

    private static string HomeOf(TargetOs os) => os == TargetOs.MacOS ? "/Users/u" : "/home/u";

    private static byte[] Native(TargetOs os) => os == TargetOs.MacOS ? FakeHost.MachO : FakeHost.Elf;

    private static FakeHost Host(TargetOs os) => new FakeHost(os, HomeOf(os)).OnPath("/usr/bin", "/bin");

    private static string Brew(TargetOs os) => os == TargetOs.MacOS ? "/opt/homebrew" : "/home/linuxbrew/.linuxbrew";

    private static string GhCopy(TargetOs os) => HomeOf(os) + "/.local/share/gh/copilot/copilot";

    /// <summary>What the launcher makes of it: the program it starts, and what it grants.</summary>
    private static CliInstall Install(TargetOs os, DetectedCli c, params string[] onDisk) =>
        CliInstall.FromDetected(os, HomeOf(os), c, new FakeFolders(os, onDisk));

    private static void NothingShared(TargetOs os, DetectedCli c)
    {
        var home = HomeOf(os);
        foreach (var shared in new[] { home, home + "/.local", home + "/.local/bin", home + "/.local/share", home + "/.local/share/gh", "/usr/local", "/usr/local/bin", "/usr/bin" })
            Assert.DoesNotContain(shared, c.ReadOnlyFolders);
        Assert.Contains(home + "/.copilot", c.ConfigFolders);
    }

    // ------------------------------------------------------------------ each place

    [Theory]
    [InlineData(TargetOs.MacOS)]
    [InlineData(TargetOs.Linux)]
    public async Task TheHomebrewCask_IsGrantedItsVersionFolder(TargetOs os)
    {
        var folder = Brew(os) + "/Caskroom/copilot-cli/1.0.73";
        var c = await Detect(Host(os).File(folder + "/copilot", Native(os)).Link(Brew(os) + "/bin/copilot", folder + "/copilot"));
        Assert.Equal((true, "homebrew", "1.0.73"), (c.Found, c.InstallKind, c.Version));
        Assert.Equal(Brew(os) + "/bin/copilot", c.LauncherPath);
        Assert.Equal([folder], c.ReadOnlyFolders);
        NothingShared(os, c);
    }

    [Theory]
    [InlineData(TargetOs.MacOS, "~/.local/bin")]
    [InlineData(TargetOs.Linux, "~/.local/bin")]
    [InlineData(TargetOs.MacOS, "/usr/local/bin")]
    [InlineData(TargetOs.Linux, "/usr/local/bin")]
    public async Task TheInstallScriptsProgram_IsGrantedAsOneFile(TargetOs os, string bin)
    {
        var exe = bin.Replace("~", HomeOf(os)) + "/copilot";
        var f = Host(os).File(exe, Native(os)).File(exe + "-other-tool", Native(os));
        var c = await Detect(f);
        Assert.Equal((true, "native", exe, exe), (c.Found, c.InstallKind, c.LauncherPath, c.ExecutablePath));
        Assert.Equal([exe], c.ReadOnlyFolders);
        NothingShared(os, c);
        var probe = Assert.Single(f.Probes);
        Assert.Equal((exe, "false"), (probe.FileName, probe.Environment["COPILOT_AUTO_UPDATE"]));

        var install = Install(os, c, exe);
        Assert.Equal([exe], install.Command);
        Assert.Equal([exe], install.ReadOnlyFolders);
    }

    [Theory]
    [InlineData(TargetOs.MacOS, "/usr/local/bin/node")]
    [InlineData(TargetOs.Linux, "/usr/local/bin/node")]
    [InlineData(TargetOs.Linux, "/usr/bin/node")]
    public async Task TheNpmPackage_IsGrantedItsFolderAndTheNodeProgramAlone(TargetOs os, string node)
    {
        const string package = "/usr/local/lib/node_modules/@github/copilot";
        const string loader = package + "/npm-loader.js";
        var c = await Detect(Host(os).OnPath("/usr/local/bin").File(loader, "#!/usr/bin/env node\n")
            .Link("/usr/local/bin/copilot", "../lib/node_modules/@github/copilot/npm-loader.js").File(node, Native(os)));
        Assert.Equal(("npm", loader), (c.InstallKind, c.ExecutablePath));
        Assert.Equal([package, node], c.ReadOnlyFolders);
        Assert.Empty(c.Problems);
        NothingShared(os, c);
        Assert.Equal([node, loader], Install(os, c, loader, node).Command);
    }

    [Theory]
    [InlineData(TargetOs.MacOS)]
    [InlineData(TargetOs.Linux)]
    public async Task GhsOwnCopy_IsRunDirectly_AndGrantedItsOwnFolder(TargetOs os)
    {
        var f = Host(os).File(GhCopy(os), Native(os)).File("/usr/bin/gh", Native(os));
        f.ShellPath = ["/usr/bin"]; // the person's terminal does not find it either
        var c = await Detect(f);
        Assert.Equal((true, "native", GhCopy(os)), (c.Found, c.InstallKind, c.ExecutablePath));
        Assert.Equal([HomeOf(os) + "/.local/share/gh/copilot"], c.ReadOnlyFolders);
        NothingShared(os, c);

        var probe = Assert.Single(f.Probes); // gh itself is never started
        Assert.Equal(GhCopy(os), probe.FileName);
        Assert.DoesNotContain("COPILOT_GH", probe.Environment.Keys);
        // It says how the person starts it, and not that the folder should go on PATH.
        Assert.Contains("'gh copilot'", Assert.Single(c.Problems));
        Assert.Equal([GhCopy(os)], Install(os, c, GhCopy(os)).Command);
    }

    [Theory]
    [InlineData(TargetOs.MacOS)]
    [InlineData(TargetOs.Linux)]
    public async Task GhsCopy_IsLookedForInXdgDataHomeFirst_ThenInTheDefaultPlace(TargetOs os)
    {
        var f = Host(os).File(GhCopy(os), Native(os));
        f.Vars["XDG_DATA_HOME"] = "/data/xdg";
        Assert.Equal(GhCopy(os), (await Detect(f)).ExecutablePath);

        var c = await Detect(f.File("/data/xdg/gh/copilot/copilot", Native(os)));
        Assert.Equal("/data/xdg/gh/copilot/copilot", c.ExecutablePath);
        Assert.Equal(["/data/xdg/gh/copilot"], c.ReadOnlyFolders);
    }

    [Theory]
    [InlineData(TargetOs.MacOS)]
    [InlineData(TargetOs.Linux)]
    public async Task WithoutGhsCopy_ItIsNotFound_WithNoProblem(TargetOs os)
    {
        var f = Host(os).File("/usr/bin/gh", Native(os)).Dir(HomeOf(os) + "/.local/share/gh/copilot");
        f.Vars["XDG_DATA_HOME"] = "/data/xdg";
        var c = await Detect(f);
        Assert.False(c.Found);
        Assert.Empty(c.Problems);
        Assert.Empty(f.Probes);
    }

    // ------------------------------------------------------------------ the order

    [Theory]
    [InlineData(TargetOs.MacOS)]
    [InlineData(TargetOs.Linux)]
    public async Task TheFirstPlaceWins_PathBeforeAll_AndGhsCopyLast(TargetOs os)
    {
        string[] order =
        [
            "/opt/tools/bin/copilot", Brew(os) + "/bin/copilot", HomeOf(os) + "/.local/bin/copilot", "/usr/local/bin/copilot",
            "/data/xdg/gh/copilot/copilot", GhCopy(os),
        ];
        for (var first = 0; first < order.Length; first++)
        {
            var f = Host(os).OnPath("/opt/tools/bin");
            f.Vars["XDG_DATA_HOME"] = "/data/xdg";
            foreach (var place in order.Skip(first)) f.File(place, Native(os));
            Assert.Equal(order[first], (await Detect(f)).LauncherPath);
        }
    }

    // ------------------------------------------------------------------ narrow grants elsewhere

    [Theory]
    [InlineData("/usr/bin/copilot", "other")]
    [InlineData("/home/u/copilot", "other")]
    [InlineData("/home/u/bin/copilot", "other")]
    public async Task AProgramAnywhereElse_IsGrantedAsOneFileToo(string exe, string kind)
    {
        var c = await Detect(new FakeHost(TargetOs.Linux, "/home/u").File(exe, FakeHost.Elf).OnPath(exe[..exe.LastIndexOf('/')]));
        Assert.Equal(kind, c.InstallKind);
        Assert.Equal([exe], c.ReadOnlyFolders);
    }

    [Theory]
    [InlineData("/home/u/.local/share/gh/copilot/copilot", "/home/u/.local/share/gh/copilot")]
    [InlineData("/opt/copilot/copilot", "/opt/copilot/copilot")]
    public async Task ALinkInASharedFolder_IsGrantedWhatItLeadsTo(string target, string grant)
    {
        var c = await Detect(new FakeHost(TargetOs.Linux, "/home/u").File(target, FakeHost.Elf)
            .Link("/home/u/.local/bin/copilot", target).OnPath("/home/u/.local/bin"));
        Assert.Equal([grant], c.ReadOnlyFolders);
        Assert.Empty(c.Problems); // 'copilot' works in the person's terminal
    }

    [Theory]
    [InlineData(TargetOs.MacOS)]
    [InlineData(TargetOs.Linux)]
    public async Task TheConfigFolders_StayBlocked_ForEveryKindOfInstall(TargetOs os)
    {
        var home = HomeOf(os);
        foreach (var exe in new[] { home + "/.local/bin/copilot", "/usr/local/bin/copilot", GhCopy(os) })
        {
            var f = Host(os).File(exe, Native(os));
            f.Vars["COPILOT_HOME"] = "/data/copilot-home";
            var c = await Detect(f);
            Assert.Equal([home + "/.copilot", "/data/copilot-home"], c.ConfigFolders);
            var install = Install(os, c, exe, home + "/.copilot/config.json", "/data/copilot-home/config.json");
            Assert.Equal([home + "/.copilot", "/data/copilot-home"], install.ConfigDenied);
        }
    }

    // ------------------------------------------------------------------ Windows, as before

    [Fact]
    public async Task Windows_LooksInNpmAndWinGetOnly_AndGrantsAsBefore()
    {
        var f = new FakeHost(TargetOs.Windows, @"C:\Users\u").OnPath(@"C:\Windows");
        f.Vars["APPDATA"] = @"C:\Users\u\AppData\Roaming";
        f.Vars["LOCALAPPDATA"] = @"C:\Users\u\AppData\Local";
        f.Vars["XDG_DATA_HOME"] = @"C:\xdg";
        f.File(@"C:\xdg\gh\copilot\copilot", FakeHost.Pe).File(@"C:\Users\u\.local\bin\copilot.exe", FakeHost.Pe);
        Assert.False((await Detect(f)).Found);

        const string package = @"C:\Users\u\AppData\Local\Microsoft\WinGet\Packages\GitHub.Copilot_Microsoft.Winget.Source_8wekyb3d8bbwe";
        f.File(package + @"\copilot.exe", FakeHost.Pe).Link(@"C:\Users\u\AppData\Local\Microsoft\WinGet\Links\copilot.exe", package + @"\copilot.exe");
        var c = await Detect(f);
        Assert.Equal("winget", c.InstallKind);
        Assert.Equal([package], c.ReadOnlyFolders);
        Assert.Contains(c.Problems, p => p.Contains("not on your PATH"));

        // Anywhere else: the folder, and node's folder for npm.
        c = await Detect(new FakeHost(TargetOs.Windows, @"C:\Users\u").File(@"D:\tools\copilot.exe", FakeHost.Pe).OnPath(@"D:\tools"));
        Assert.Equal("other", c.InstallKind);
        Assert.Equal([@"D:\tools"], c.ReadOnlyFolders);
        c = await Detect(new FakeHost(TargetOs.Windows, @"C:\Users\u").File(@"D:\npm\node_modules\@github\copilot\npm-loader.js", "#!/usr/bin/env node\n")
            .File(@"D:\npm\copilot.cmd", "\"%~dp0\\node.exe\" \"%~dp0\\node_modules\\@github\\copilot\\npm-loader.js\" %*\r\n")
            .File(@"C:\Program Files\nodejs\node.exe", FakeHost.Pe).OnPath(@"D:\npm", @"C:\Program Files\nodejs"));
        Assert.Equal([@"D:\npm\node_modules\@github\copilot", @"C:\Program Files\nodejs"], c.ReadOnlyFolders);
    }
}
