using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Scripts;
using Yawble.Core.Tests.Policy;
using Xunit;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// macOS: a script's Node.js where the person installed it (Homebrew, the nodejs.org installer) is found, put on the run's
/// PATH, and granted read-only as exactly its own prefix, never a whole Homebrew prefix or /usr/local. Fake disks and fake
/// load commands only: no real program is started.
/// </summary>
public sealed class MacNodeToolsTests
{
    private const string App = "/Users/a/Library/Application Support/Yawble";
    private const string Home = "/Users/a";

    /// <summary>A Dock launch: launchd's PATH, /etc/paths, then the known folders.</summary>
    private static readonly string[] Folders = ["/usr/bin", "/bin", "/usr/sbin", "/sbin", "/usr/local/bin", .. HostTools.MacKnownFolders];

    private const string Keg = "/opt/homebrew/Cellar/node@22/22.22.0";

    /// <summary>Homebrew's node@22 behind its bin link, loading libuv and openssl@3 (whose libssl loads libcrypto) through opt/ links.</summary>
    private static readonly Dictionary<string, string?> Homebrew = new()
    {
        ["/opt/homebrew/bin/node"] = Keg + "/bin/node",
        [Keg + "/bin/node"] = null,
        ["/usr/local/share/dotnet/dotnet"] = null,
    };

    private static readonly Dictionary<string, string> HomebrewLinks = new()
    {
        ["/opt/homebrew/opt/libuv/lib/libuv.1.dylib"] = "/opt/homebrew/Cellar/libuv/1.51.0/lib/libuv.1.dylib",
        ["/opt/homebrew/opt/openssl@3/lib/libssl.3.dylib"] = "/opt/homebrew/Cellar/openssl@3/3.5.0/lib/libssl.3.dylib",
        ["/opt/homebrew/opt/openssl@3/lib/libcrypto.3.dylib"] = "/opt/homebrew/Cellar/openssl@3/3.5.0/lib/libcrypto.3.dylib",
    };

    private static IReadOnlyList<string> HomebrewLibraries(string program) => program switch
    {
        Keg + "/bin/node" =>
        [
            "/opt/homebrew/opt/libuv/lib/libuv.1.dylib", "/opt/homebrew/opt/openssl@3/lib/libssl.3.dylib",
            "/usr/lib/libSystem.B.dylib", "/usr/lib/libc++.1.dylib", "@rpath/libnode.127.dylib",
            "/usr/local/opt/zlib/lib/libz.1.dylib", // another prefix's: not this Homebrew's, never granted
        ],
        "/opt/homebrew/Cellar/openssl@3/3.5.0/lib/libssl.3.dylib" => ["/opt/homebrew/opt/openssl@3/lib/libcrypto.3.dylib", "/usr/lib/libSystem.B.dylib"],
        _ => ["/usr/lib/libSystem.B.dylib"],
    };

    private static HostToolSet DetectHomebrew() => HostTools.DetectMacTools(App, Folders, Home, Homebrew.ContainsKey,
        p => Homebrew.TryGetValue(p, out var r) ? r : HomebrewLinks.GetValueOrDefault(p), _ => false, HomebrewLibraries);

    [Fact]
    public void AHomebrewNode_IsOnPathAtItsRealBinFolder_AndGrantedExactlyItsKegAndItsLibrariesKegs()
    {
        var found = DetectHomebrew();

        Assert.Equal(["/usr/local/share/dotnet", Keg + "/bin"], found.PathFolders);
        Assert.Equal(["/usr/local/share/dotnet", Keg, "/opt/homebrew/Cellar/libuv/1.51.0", "/opt/homebrew/Cellar/openssl@3/3.5.0"], found.ReadOnly);
        AssertNothingBroad(found.ReadOnly);
        // The opt links its load commands go through, as links; no etc folder there (folderExists is false), no zlib of /usr/local.
        Assert.Equal(["/opt/homebrew/opt/libuv", "/opt/homebrew/opt/openssl@3"], found.Links);
        AssertNothingBroad(found.Links);
    }

    // ---- The opt links, OpenSSL's config folder and its CA store.

    /// <summary>A Homebrew prefix's node@22 loading libuv, icu4c@77 and openssl@3 through opt links, with OpenSSL's etc folder.</summary>
    private sealed class BrewLayout
    {
        public string Prefix { get; }
        public Dictionary<string, string?> Files { get; } = new();
        public Dictionary<string, string> Links { get; } = new();
        public HashSet<string> Dirs { get; } = new();
        public Dictionary<string, IReadOnlyList<string>> Loads { get; } = new();
        public string NodeKeg => Prefix + "/Cellar/node@22/22.22.0";

        public BrewLayout(string prefix, bool openssl = true, string? certTarget = "etc/ca-certificates/cert.pem")
        {
            Prefix = prefix;
            Files[prefix + "/bin/node"] = NodeKeg + "/bin/node";
            Files[NodeKeg + "/bin/node"] = null;
            Lib("libuv", "1.51.0", "libuv.1.dylib");
            Lib("icu4c@77", "77.1", "libicuuc.77.dylib");
            List<string> nodeLoads = [Opt("libuv", "libuv.1.dylib"), Opt("icu4c@77", "libicuuc.77.dylib"), "/usr/lib/libSystem.B.dylib", "@rpath/libnode.127.dylib"];
            if (openssl)
            {
                Lib("openssl@3", "3.5.0", "libssl.3.dylib");
                Lib("openssl@3", "3.5.0", "libcrypto.3.dylib");
                nodeLoads.Add(Opt("openssl@3", "libssl.3.dylib"));
                Loads[prefix + "/Cellar/openssl@3/3.5.0/lib/libssl.3.dylib"] = [Opt("openssl@3", "libcrypto.3.dylib"), "/usr/lib/libSystem.B.dylib"];
            }
            Loads[NodeKeg + "/bin/node"] = nodeLoads;
            // OpenSSL's etc folder is there either way: only an openssl keg among the kegs makes it a grant.
            Dirs.Add(prefix + "/etc/openssl@3");
            Dirs.Add(prefix + "/etc/openssl@3/certs"); // a real folder inside etc/openssl@3: no grant of its own
            if (certTarget is not null)
            {
                Files[prefix + "/etc/openssl@3/cert.pem"] = null;
                Links[prefix + "/etc/openssl@3/cert.pem"] = certTarget.StartsWith('/') ? certTarget : prefix + "/" + certTarget;
            }
        }

        private string Opt(string formula, string file) => Prefix + "/opt/" + formula + "/lib/" + file;

        private void Lib(string formula, string version, string file) =>
            Links[Opt(formula, file)] = Prefix + "/Cellar/" + formula + "/" + version + "/lib/" + file;

        public HostToolSet Detect(params string[] folders) => HostTools.DetectMacTools(App, folders.Length > 0 ? folders : Folders, Home,
            Files.ContainsKey, p => Files.GetValueOrDefault(p) ?? Links.GetValueOrDefault(p), Dirs.Contains,
            p => Loads.TryGetValue(p, out var l) ? l : ["/usr/lib/libSystem.B.dylib"]);
    }

    [Fact]
    public void AHomebrewNodeWithOpenSsl_GetsItsOptLinksAsLinks_AndOpenSslsEtcFolder_AndTheCaFolderItsCertPemLeadsTo()
    {
        var brew = new BrewLayout("/opt/homebrew");
        var found = brew.Detect();

        Assert.Equal([brew.NodeKeg + "/bin"], found.PathFolders);
        Assert.Equal([brew.NodeKeg, "/opt/homebrew/Cellar/libuv/1.51.0", "/opt/homebrew/Cellar/icu4c@77/77.1", "/opt/homebrew/Cellar/openssl@3/3.5.0",
            "/opt/homebrew/etc/openssl@3", "/opt/homebrew/etc/ca-certificates"], found.ReadOnly);
        Assert.Equal(["/opt/homebrew/opt/libuv", "/opt/homebrew/opt/icu4c@77", "/opt/homebrew/opt/openssl@3"], found.Links);
        AssertNothingBroad(found.ReadOnly);
        AssertNothingBroad(found.Links);
        AssertInside("/opt/homebrew", found);
    }

    [Fact]
    public void AHomebrewNodeWithoutOpenSsl_GetsNoEtcGrants()
    {
        var brew = new BrewLayout("/opt/homebrew", openssl: false);
        var found = brew.Detect();

        Assert.Equal([brew.NodeKeg, "/opt/homebrew/Cellar/libuv/1.51.0", "/opt/homebrew/Cellar/icu4c@77/77.1"], found.ReadOnly);
        Assert.Equal(["/opt/homebrew/opt/libuv", "/opt/homebrew/opt/icu4c@77"], found.Links);
        Assert.DoesNotContain(found.ReadOnly, g => g.Contains("/etc/", StringComparison.Ordinal));
    }

    [Fact]
    public void AnIntelHomebrewNode_GetsTheSameUnderUsrLocal_NeverUsrLocalItself()
    {
        var brew = new BrewLayout("/usr/local");
        var found = brew.Detect("/usr/bin", "/bin", "/usr/local/bin");

        Assert.Equal([brew.NodeKeg + "/bin"], found.PathFolders);
        Assert.Equal([brew.NodeKeg, "/usr/local/Cellar/libuv/1.51.0", "/usr/local/Cellar/icu4c@77/77.1", "/usr/local/Cellar/openssl@3/3.5.0",
            "/usr/local/etc/openssl@3", "/usr/local/etc/ca-certificates"], found.ReadOnly);
        Assert.Equal(["/usr/local/opt/libuv", "/usr/local/opt/icu4c@77", "/usr/local/opt/openssl@3"], found.Links);
        AssertNothingBroad(found.ReadOnly);
        AssertNothingBroad(found.Links);
        foreach (var broad in new[] { "/usr/local/opt", "/usr/local/Cellar", "/usr/local/etc" })
            Assert.DoesNotContain(broad, found.ReadOnly.Concat(found.Links));
        AssertInside("/usr/local", found);
    }

    [Theory]
    [InlineData("/private/etc/ssl/cert.pem")]            // out of the prefix
    [InlineData("/Users/a/certs/cert.pem")]              // the home
    [InlineData("cert.pem")]                             // the prefix itself (<prefix>/cert.pem)
    [InlineData("etc/cert.pem")]                         // <prefix>/etc as a whole
    [InlineData("opt/ca-certificates/share/cert.pem")]   // through opt: never
    [InlineData("Cellar/ca-certificates/2025/share/cert.pem")] // a keg: never
    public void ACertPemLinkLeavingTheCaFolderRule_IsNotGranted_ButTheRestIs(string target)
    {
        var brew = new BrewLayout("/opt/homebrew", certTarget: target);
        var found = brew.Detect();

        Assert.Equal([brew.NodeKeg, "/opt/homebrew/Cellar/libuv/1.51.0", "/opt/homebrew/Cellar/icu4c@77/77.1", "/opt/homebrew/Cellar/openssl@3/3.5.0",
            "/opt/homebrew/etc/openssl@3"], found.ReadOnly);
        Assert.Equal(["/opt/homebrew/opt/libuv", "/opt/homebrew/opt/icu4c@77", "/opt/homebrew/opt/openssl@3"], found.Links);
        AssertNothingBroad(found.ReadOnly);
        AssertInside("/opt/homebrew", found);
    }

    [Fact]
    public void ACertPemThatIsNoLink_IsInsideTheEtcFolderAlready_AndACertsLinkLeadsToItsCaFolder()
    {
        var brew = new BrewLayout("/opt/homebrew", certTarget: null);
        brew.Files["/opt/homebrew/etc/openssl@3/cert.pem"] = null; // a plain file
        brew.Links["/opt/homebrew/etc/openssl@3/certs"] = "/opt/homebrew/etc/ca-certificates/certs";
        var found = brew.Detect();

        Assert.Equal(["/opt/homebrew/etc/openssl@3", "/opt/homebrew/etc/ca-certificates/certs"], found.ReadOnly.Skip(4));
    }

    /// <summary>Every grant and link of a Homebrew node is strictly inside its prefix.</summary>
    private static void AssertInside(string prefix, HostToolSet found)
    {
        foreach (var g in found.ReadOnly.Concat(found.Links).Where(g => g != "/usr/local/share/dotnet"))
            Assert.StartsWith(prefix + "/", g);
    }

    [Fact]
    public void ANodejsOrgNode_IsGrantedAsTheProgramFileAndItsNodeModules_AndUsrLocalBinIsAlreadyOnPath()
    {
        var files = new HashSet<string> { "/usr/local/bin/node" };
        var found = HostTools.DetectMacTools(App, Folders, Home, files.Contains, _ => null,
            folderExists: f => f == "/usr/local/lib/node_modules", libraries: _ => ["/usr/lib/libSystem.B.dylib"]);

        Assert.Empty(found.PathFolders); // /usr/local/bin is one of HostTools.MacRunPath: on every run's PATH, never granted
        Assert.Equal(["/usr/local/bin/node", "/usr/local/lib/node_modules"], found.ReadOnly);
        AssertNothingBroad(found.ReadOnly);
    }

    [Fact]
    public void ANodeElsewhere_IsOnPathAtItsBinFolder_AndGrantedAsTheProgramFile()
    {
        var files = new HashSet<string> { "/opt/node-v22/bin/node" };
        var found = HostTools.DetectMacTools(App, ["/opt/node-v22/bin", .. Folders], Home, files.Contains, _ => null,
            folderExists: _ => false, libraries: _ => []);

        Assert.Equal(["/opt/node-v22/bin"], found.PathFolders);
        Assert.Equal(["/opt/node-v22/bin/node"], found.ReadOnly);
    }

    [Theory]
    [InlineData(App + "/bin/node")]
    [InlineData(Home + "/node")]
    [InlineData("/node")]
    public void NoNodeInTheAppsRootTheHomeItselfOrTheRoot_IsUsed(string program)
    {
        var dir = program[..program.LastIndexOf('/')];
        var found = HostTools.DetectMacTools(App, [dir == "" ? "/" : dir], Home, p => p.TrimStart('/') == program.TrimStart('/'), _ => null, _ => true, _ => []);
        Assert.Empty(found.PathFolders);
        Assert.Empty(found.ReadOnly);
    }

    [Fact]
    public void NoNodeAnywhere_NothingForNode()
    {
        var found = HostTools.DetectMacTools(App, Folders, Home, _ => false, _ => null, _ => true, _ => []);
        Assert.Empty(found.PathFolders);
        Assert.Empty(found.ReadOnly);
    }

    [Fact]
    public void TheDetectedDotnetFolderIsStillTheOnlyPathFolderWithoutNode()
    {
        var files = new Dictionary<string, string?> { ["/opt/homebrew/bin/dotnet"] = "/usr/local/share/dotnet/dotnet" };
        Assert.Equal(["/usr/local/share/dotnet"], HostTools.DetectMac(App, Folders, Home, files.ContainsKey, p => files.GetValueOrDefault(p)));
    }

    /// <summary>No grant is a whole Homebrew prefix, /usr/local, the home or the root.</summary>
    private static void AssertNothingBroad(IReadOnlyList<string> grants)
    {
        foreach (var broad in new[] { "/", "/opt", "/opt/homebrew", "/opt/homebrew/Cellar", "/opt/homebrew/opt", "/usr", "/usr/local", "/usr/local/bin", "/usr/local/lib", "/Users", Home })
            Assert.DoesNotContain(broad, grants);
        Assert.All(grants, g => Assert.False(Home.StartsWith(g + "/", StringComparison.Ordinal), g));
    }

    // ---- NodeProgram on macOS: the run's tool folders, then the system folders every run reads.

    [Fact]
    public void OnMacOS_NodeIsFoundInTheHomebrewBinFolder_OrInUsrLocalBin()
    {
        var homebrew = new NodeProgram(p => p == Keg + "/bin/node", _ => new Version(22, 22, 0));
        Assert.Equal(new NodeFound(Keg + "/bin/node", new Version(22, 22, 0)), homebrew.Find(TargetOs.MacOS, DetectHomebrew().PathFolders));

        var pkg = new NodeProgram(p => p == "/usr/local/bin/node", _ => new Version(22, 11, 0));
        Assert.Equal(new NodeFound("/usr/local/bin/node", new Version(22, 11, 0)), pkg.Find(TargetOs.MacOS, []));
        Assert.Equal(["/usr/local/share/dotnet", .. HostTools.MacRunPath], NodeProgram.SearchFolders(TargetOs.MacOS, ["/usr/local/share/dotnet"]));
    }

    [Fact]
    public void OnMacOS_ANode20IsFound_AndItsVersionIsWhatTheLaunchRefuses()
    {
        var old = new NodeProgram(p => p == "/usr/local/bin/node", _ => new Version(20, 18, 1)).Find(TargetOs.MacOS, []);
        Assert.Equal(new Version(20, 18, 1), old!.Version);
        Assert.True(old.Version < NodeProgram.Minimum);
        Assert.Null(new NodeProgram(_ => false, _ => new Version(22, 0)).Find(TargetOs.MacOS, []));
    }

    // ---- The compiled request: the bin folder on PATH, the grants exactly as detected.

    private static (List<string> Path, List<string> ReadOnly, List<string> Problems) Compile(HostToolSet tools,
        Func<string, string>? canonicalize = null, TargetOs os = TargetOs.MacOS)
    {
        var run = PolicyFixtures.Run(os, CredentialMode.ClaudeGatewaySignIn);
        run = run with { Layout = run.Layout with { HostToolFolders = tools.PathFolders, HostToolGrants = tools.ReadOnly, HostToolLinks = tools.Links } };
        var c = SandboxRequestCompiler.Compile(PolicyFixtures.Global, null, null, run, canonicalize);
        var env = c.Request["process"]!["env"]!.AsArray().Select(e => e!.GetValue<string>().Split('=', 2)).ToDictionary(p => p[0], p => p[1]);
        var ro = c.Request["filesystem"]!["readonlyPaths"]!.AsArray().Select(e => e!.GetValue<string>()).ToList();
        var bare = PolicyFixtures.Run(os, CredentialMode.ClaudeGatewaySignIn);
        var before = SandboxRequestCompiler.Compile(PolicyFixtures.Global, null, null, bare, canonicalize)
            .Request["filesystem"]!["readonlyPaths"]!.AsArray().Select(e => e!.GetValue<string>()).ToList();
        return ([.. env["PATH"].Split(':')], ro.Except(before).ToList(), [.. SandboxRequestInvariants.Check(c, run, canonicalize)]);
    }

    [Fact]
    public void AHomebrewNodesRequest_HasItsBinOnPath_AndExactlyTheDetectedGrants()
    {
        var tools = DetectHomebrew();
        var (path, added, problems) = Compile(tools);
        Assert.True(path.IndexOf(Keg + "/bin") < path.IndexOf("/usr/bin"));
        Assert.Equal([.. tools.ReadOnly, .. tools.Links], added);
        Assert.DoesNotContain(Keg + "/bin", added);
        Assert.Empty(problems);
    }

    [Fact]
    public void TheOptLinks_AreGrantedAsTheLinksThemselves_EvenWhereEveryOtherGrantIsCanonicalised()
    {
        var brew = new BrewLayout("/opt/homebrew");
        var tools = brew.Detect();
        // The real host's canonicaliser: each opt link is its keg (the keg is granted already, so it would simply vanish).
        var kegs = new Dictionary<string, string>
        {
            ["/opt/homebrew/opt/libuv"] = "/opt/homebrew/Cellar/libuv/1.51.0",
            ["/opt/homebrew/opt/icu4c@77"] = "/opt/homebrew/Cellar/icu4c@77/77.1",
            ["/opt/homebrew/opt/openssl@3"] = "/opt/homebrew/Cellar/openssl@3/3.5.0",
        };
        var (_, added, problems) = Compile(tools, p => kegs.GetValueOrDefault(p, p));

        Assert.Equal([.. tools.ReadOnly, "/opt/homebrew/opt/libuv", "/opt/homebrew/opt/icu4c@77", "/opt/homebrew/opt/openssl@3"], added);
        Assert.DoesNotContain("/opt/homebrew/opt", added);
        Assert.DoesNotContain("/opt/homebrew", added);
        Assert.Empty(problems);
    }

    [Fact]
    public void LinkGrants_AreMacOSOnly_AndNeverTheRoot()
    {
        var (_, added, _) = Compile(new HostToolSet([], [], ["/opt/homebrew/opt/libuv"]), os: TargetOs.Linux);
        Assert.DoesNotContain("/opt/homebrew/opt/libuv", added);
        Assert.Throws<ArgumentException>(() => Compile(new HostToolSet([], [], ["/"])));
    }

    [Fact]
    public void ANodejsOrgNodesRequest_GrantsTheSingleFile_NotUsrLocalBin()
    {
        var (path, added, problems) = Compile(new HostToolSet([], ["/usr/local/bin/node", "/usr/local/lib/node_modules"]));
        Assert.Contains("/usr/local/bin", path);
        Assert.Equal(["/usr/local/bin/node", "/usr/local/lib/node_modules"], added);
        Assert.Empty(problems);
    }

    [Fact]
    public void WithoutSeparateGrants_TheToolFoldersAreTheGrants()
    {
        var run = PolicyFixtures.Run(TargetOs.MacOS, CredentialMode.ClaudeGatewaySignIn);
        var layout = run.Layout with { HostToolFolders = ["/usr/local/share/dotnet"] };
        Assert.Contains("/usr/local/share/dotnet", layout.ImplicitReadonly);
        Assert.DoesNotContain("/usr/local/share/dotnet", (layout with { HostToolGrants = [] }).ImplicitReadonly);
    }

    // ---- The launcher reads both lists at every launch.

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheLauncherPutsTheToolsPathFoldersOnPath_AndGrantsTheirReadOnlyList()
    {
        string? bin = null, prefix = null;
        await using var kit = await LaunchKit.StartAsync(hostWith: (root, host) =>
        {
            prefix = Path.Combine(root, "tools", "node");
            bin = Path.Combine(prefix, "bin");
            Directory.CreateDirectory(bin);
            return host with { ToolsNow = () => new HostToolSet([bin], [prefix]) };
        });
        JsonObject? seen = null;
        kit.Backend.Script = (request, process) => { seen = request; process.Exit(0); return Task.CompletedTask; };

        var outcome = await kit.Launcher.RunAsync(new LaunchRequest("alpha", "dev1", RunKind.Headless, "hi", null), Ct);

        Assert.Equal(RunEnd.Completed, outcome.End);
        var ro = seen!["filesystem"]!["readonlyPaths"]!.AsArray().Select(e => e!.GetValue<string>()).ToList();
        Assert.Contains(prefix!, ro);
        Assert.DoesNotContain(bin!, ro);
        var pathVar = seen["process"]!["env"]!.AsArray().Select(e => e!.GetValue<string>()).First(e => e.StartsWith("PATH=", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(bin!, pathVar.Split('=', 2)[1].Split(Path.PathSeparator));
    }

    // ---- The load commands, read from the file (never by running it).

    [Fact]
    public void TheLibrariesAProgramLoads_AreReadFromItsLoadCommands_InEverySliceOfAUniversalFile()
    {
        var dir = Directory.CreateTempSubdirectory("yawble-macho-").FullName;
        try
        {
            var thin = Path.Combine(dir, "node");
            File.WriteAllBytes(thin, Thin(["/opt/homebrew/opt/libuv/lib/libuv.1.dylib", "/usr/lib/libSystem.B.dylib"]));
            Assert.Equal(["/opt/homebrew/opt/libuv/lib/libuv.1.dylib", "/usr/lib/libSystem.B.dylib"], MachO.Dylibs(thin));

            var fat = Path.Combine(dir, "universal");
            File.WriteAllBytes(fat, Fat(Thin(["/opt/homebrew/opt/icu4c@77/lib/libicuuc.77.dylib", "/usr/lib/libSystem.B.dylib"]),
                Thin(["/usr/lib/libSystem.B.dylib", "/usr/local/opt/icu4c@77/lib/libicuuc.77.dylib"])));
            Assert.Equal(["/opt/homebrew/opt/icu4c@77/lib/libicuuc.77.dylib", "/usr/lib/libSystem.B.dylib", "/usr/local/opt/icu4c@77/lib/libicuuc.77.dylib"],
                MachO.Dylibs(fat));

            var text = Path.Combine(dir, "node.sh");
            File.WriteAllText(text, "#!/bin/sh\nexec node \"$@\"\n");
            Assert.Empty(MachO.Dylibs(text));
            Assert.Empty(MachO.Dylibs(Path.Combine(dir, "missing")));
            File.WriteAllBytes(Path.Combine(dir, "cut"), Thin(["/usr/lib/libSystem.B.dylib"])[..40]);
            Assert.Empty(MachO.Dylibs(Path.Combine(dir, "cut")));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    /// <summary>A 64-bit Mach-O file with an LC_SEGMENT_64-like command, then one LC_LOAD_DYLIB per library.</summary>
    private static byte[] Thin(IEnumerable<string> libraries)
    {
        var commands = new MemoryStream();
        var count = 0;
        void U32(Stream s, uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); s.Write(b); }
        U32(commands, 0x19); U32(commands, 16); U32(commands, 0); U32(commands, 0); count++;
        foreach (var lib in libraries)
        {
            var name = Encoding.UTF8.GetBytes(lib);
            var size = (uint)((24 + name.Length + 1 + 7) / 8 * 8);
            U32(commands, 0xc); U32(commands, size); U32(commands, 24); U32(commands, 2); U32(commands, 0x10000); U32(commands, 0x10000);
            commands.Write(name);
            commands.Write(new byte[size - 24 - name.Length]);
            count++;
        }
        var file = new MemoryStream();
        U32(file, 0xfeedfacf); U32(file, 0x0100000c); U32(file, 0); U32(file, 2); U32(file, (uint)count); U32(file, (uint)commands.Length); U32(file, 0); U32(file, 0);
        commands.Position = 0;
        commands.CopyTo(file);
        return file.ToArray();
    }

    /// <summary>A universal file holding the slices at 4096-byte offsets.</summary>
    private static byte[] Fat(params byte[][] slices)
    {
        var file = new MemoryStream();
        void U32(uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); file.Write(b); }
        U32(0xcafebabe); U32((uint)slices.Length);
        for (var i = 0; i < slices.Length; i++) { U32(0x0100000c); U32(0); U32((uint)(4096 * (i + 1))); U32((uint)slices[i].Length); U32(12); }
        for (var i = 0; i < slices.Length; i++)
        {
            file.Write(new byte[4096 * (i + 1) - file.Length]);
            file.Write(slices[i]);
        }
        return file.ToArray();
    }
}
