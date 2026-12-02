using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Tests.Policy;
using Xunit;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// Bypass inputs for HostTools.DetectMacTools' opt links, OpenSSL etc grants and CA folders, and
/// the compiled macOS request (links unresolved, never broad, ignored off macOS). Fake disks only.
/// </summary>
public sealed class MacNodeToolsVerifyTests
{
    private const string App = "/Users/a/Library/Application Support/Yawble";
    private const string Home = "/Users/a";
    private const string Brew = "/opt/homebrew";
    private const string NodeKeg = Brew + "/Cellar/node@22/22.22.0";
    private const string SslKeg = Brew + "/Cellar/openssl@3/3.5.0";

    /// <summary>A node@22 keg whose load commands are <paramref name="loads"/>; <paramref name="real"/> maps any path to its real path.</summary>
    private sealed class Disk
    {
        public Dictionary<string, string?> Real { get; } = new() { [Brew + "/bin/node"] = NodeKeg + "/bin/node", [NodeKeg + "/bin/node"] = null };
        public HashSet<string> Files { get; } = [Brew + "/bin/node", NodeKeg + "/bin/node"];
        public HashSet<string> Dirs { get; } = [];
        public Dictionary<string, IReadOnlyList<string>> Loads { get; } = new();

        public HostToolSet Detect(string folder = Brew + "/bin") => HostTools.DetectMacTools(App, [folder], Home, Files.Contains,
            p => Real.GetValueOrDefault(p), Dirs.Contains, p => Loads.TryGetValue(p, out var l) ? l : []);

        /// <summary>The usual openssl@3 through its opt link, with etc/openssl@3 present.</summary>
        public Disk WithOpenSsl()
        {
            Loads[NodeKeg + "/bin/node"] = [Brew + "/opt/openssl@3/lib/libssl.3.dylib"];
            Real[Brew + "/opt/openssl@3/lib/libssl.3.dylib"] = SslKeg + "/lib/libssl.3.dylib";
            Dirs.Add(Brew + "/etc/openssl@3");
            return this;
        }
    }

    private static void AssertNarrow(HostToolSet found)
    {
        string[] broad = ["/", "/opt", Brew, Brew + "/opt", Brew + "/Cellar", Brew + "/etc", "/usr", "/usr/local", "/usr/local/opt", "/usr/local/etc", "/private/etc", "/etc", Home];
        foreach (var g in found.ReadOnly.Concat(found.Links))
        {
            Assert.DoesNotContain(g, broad);
            Assert.DoesNotContain("/../", g + "/");
            Assert.DoesNotContain("/./", g + "/");
            Assert.StartsWith(Brew + "/", g);
        }
        foreach (var link in found.Links)
            Assert.Matches(@"^/opt/homebrew/opt/[^/]+$", link);
    }

    [Fact]
    public void AnOptLinkPointingOutsideThePrefix_OrIntoAnotherPrefixsKeg_IsNeitherGrantedNorItsLink()
    {
        var disk = new Disk();
        disk.Loads[NodeKeg + "/bin/node"] = [Brew + "/opt/evil/lib/libevil.dylib", Brew + "/opt/other/lib/libother.dylib"];
        disk.Real[Brew + "/opt/evil/lib/libevil.dylib"] = "/private/etc/evil/libevil.dylib";
        disk.Real[Brew + "/opt/other/lib/libother.dylib"] = "/usr/local/Cellar/other/1.0/lib/libother.dylib";

        var found = disk.Detect();

        Assert.Equal([NodeKeg], found.ReadOnly);
        Assert.Empty(found.Links);
    }

    [Theory]
    [InlineData(Brew + "/opt/../Cellar/libuv/1.51.0/lib/libuv.1.dylib", Brew + "/Cellar/libuv/1.51.0/lib/libuv.1.dylib")] // formula ".." in opt
    [InlineData(Brew + "/opt/./libuv/lib/libuv.1.dylib", Brew + "/Cellar/libuv/1.51.0/lib/libuv.1.dylib")]           // formula "."
    [InlineData(Brew + "/opt//libuv/lib/libuv.1.dylib", Brew + "/Cellar/libuv/1.51.0/lib/libuv.1.dylib")]            // empty formula
    public void AFormulaNamedDotDotOrDotOrEmpty_GivesNoLink_OnlyTheRealKeg(string installName, string real)
    {
        var disk = new Disk();
        disk.Loads[NodeKeg + "/bin/node"] = [installName];
        disk.Real[installName] = real;

        var found = disk.Detect();

        Assert.Equal([NodeKeg, Brew + "/Cellar/libuv/1.51.0"], found.ReadOnly);
        Assert.Empty(found.Links);
    }

    [Theory]
    [InlineData(Brew + "/Cellar/../etc/lib/libx.dylib")]       // a "keg" named ..
    [InlineData(Brew + "/Cellar/x/../../etc/lib/libx.dylib")]  // a keg version ..
    [InlineData(Brew + "/Cellar/./1/lib/libx.dylib")]
    public void ALibraryWhoseRealPathHasADotDotKeg_IsNotGranted(string real)
    {
        var disk = new Disk();
        disk.Loads[NodeKeg + "/bin/node"] = [Brew + "/opt/x/lib/libx.dylib"];
        disk.Real[Brew + "/opt/x/lib/libx.dylib"] = real;

        var found = disk.Detect();

        Assert.Equal([NodeKeg], found.ReadOnly);
        Assert.Empty(found.Links);
    }

    [Theory]
    [InlineData(Brew + "/opt/libuv/../../../../etc/libx.dylib", "/etc/libx.dylib")]
    [InlineData(Brew + "/opt/libuv/../../../../Users/a/lib/libx.dylib", "/Users/a/lib/libx.dylib")]
    [InlineData(Brew + "/opt/libuv/../../../../usr/local/Cellar/x/1/lib/libx.dylib", "/usr/local/Cellar/x/1/lib/libx.dylib")]
    public void AnInstallNameClimbingOutWithDotDot_GrantsNothing(string installName, string real)
    {
        var disk = new Disk();
        disk.Loads[NodeKeg + "/bin/node"] = [installName];
        disk.Real[installName] = real;

        var found = disk.Detect();

        Assert.Equal([NodeKeg], found.ReadOnly);
        Assert.Empty(found.Links);
    }

    [Fact]
    public void AnInstallNameWithDotDotIntoAKegOfThePrefix_GivesOnlyThatKeg_AndANarrowOptLink()
    {
        var name = Brew + "/opt/libuv/../../Cellar/openssl@3/3.5.0/lib/libssl.3.dylib";
        var disk = new Disk();
        disk.Loads[NodeKeg + "/bin/node"] = [name];
        disk.Real[name] = SslKeg + "/lib/libssl.3.dylib";

        var found = disk.Detect();

        Assert.Equal([NodeKeg, SslKeg], found.ReadOnly);
        Assert.Equal([Brew + "/opt/libuv"], found.Links); // the first segment only: never opt itself, never ".."
        AssertNarrow(found);
        var (added, _) = Compile(found);
        Assert.DoesNotContain(Brew + "/opt", added);
    }

    [Fact]
    public void AnOpenSslKegInAnotherPrefix_GivesNoEtcGrants_AndNothingOfThatPrefix()
    {
        var disk = new Disk();
        disk.Loads[NodeKeg + "/bin/node"] = [Brew + "/opt/openssl@3/lib/libssl.3.dylib", "/usr/local/opt/openssl@3/lib/libssl.3.dylib"];
        disk.Real[Brew + "/opt/openssl@3/lib/libssl.3.dylib"] = "/usr/local/Cellar/openssl@3/3.5.0/lib/libssl.3.dylib";
        disk.Real["/usr/local/opt/openssl@3/lib/libssl.3.dylib"] = "/usr/local/Cellar/openssl@3/3.5.0/lib/libssl.3.dylib";
        disk.Dirs.Add(Brew + "/etc/openssl@3");
        disk.Dirs.Add("/usr/local/etc/openssl@3");

        var found = disk.Detect();

        Assert.Equal([NodeKeg], found.ReadOnly);
        Assert.Empty(found.Links);
    }

    [Fact]
    public void ACertPemLinkChainThatLoops_GivesOnlyTheEtcFolder()
    {
        // The core's RealPath gives null when File.ResolveLinkTarget throws (a loop: too many levels of links).
        var disk = new Disk().WithOpenSsl();
        disk.Files.Add(Brew + "/etc/openssl@3/cert.pem");
        disk.Real[Brew + "/etc/openssl@3/cert.pem"] = null;

        var found = disk.Detect();

        Assert.Equal([NodeKeg, SslKeg, Brew + "/etc/openssl@3"], found.ReadOnly);
        Assert.Equal([Brew + "/opt/openssl@3"], found.Links);
    }

    [Theory]
    [InlineData(Brew + "/etc")]                    // <prefix>/etc itself
    [InlineData(Brew + "/etc/")]
    [InlineData(Brew)]                             // the prefix
    [InlineData(Brew + "/etc/openssl@3")]          // the config folder itself
    [InlineData(Brew + "/etc/openssl@3/certs.d")]  // inside the config folder
    [InlineData(Brew + "/opt/ca-certificates")]
    [InlineData(Brew + "/Cellar/ca-certificates/2025")]
    [InlineData(Brew + "/etc/../etc")]
    [InlineData(Brew + "/etc/./ca")]
    [InlineData(Brew + "/lib")]                    // one level below the prefix: never
    [InlineData(Brew + "/share")]
    [InlineData("/private/etc/ssl/certs")]
    [InlineData("/")]
    public void ACertsLinkLeadingToEtcOrThePrefixOrOut_IsNotGranted(string target)
    {
        var disk = new Disk().WithOpenSsl();
        disk.Dirs.Add(Brew + "/etc/openssl@3/certs");
        disk.Real[Brew + "/etc/openssl@3/certs"] = target;

        var found = disk.Detect();

        Assert.Equal([NodeKeg, SslKeg, Brew + "/etc/openssl@3"], found.ReadOnly);
        AssertNarrow(found);
    }

    [Fact]
    public void ACertsLinkToTheCaFolder_IsGranted()
    {
        var disk = new Disk().WithOpenSsl();
        disk.Dirs.Add(Brew + "/etc/openssl@3/certs");
        disk.Real[Brew + "/etc/openssl@3/certs"] = Brew + "/etc/ca-certificates/certs";

        Assert.Equal([NodeKeg, SslKeg, Brew + "/etc/openssl@3", Brew + "/etc/ca-certificates/certs"], disk.Detect().ReadOnly);
    }

    [Fact]
    public void NoOpenSslKeg_NoEtcGrant_EvenWithTheEtcFolderAndACertPemLink()
    {
        var disk = new Disk();
        disk.Dirs.Add(Brew + "/etc/openssl@3");
        disk.Files.Add(Brew + "/etc/openssl@3/cert.pem");
        disk.Real[Brew + "/etc/openssl@3/cert.pem"] = Brew + "/etc/ca-certificates/cert.pem";

        var found = disk.Detect();

        Assert.Equal([NodeKeg], found.ReadOnly);
    }

    [Fact]
    public void AnEtcFolderOfAKegThatIsNotOpenSsl_IsNotGranted()
    {
        var disk = new Disk();
        disk.Loads[NodeKeg + "/bin/node"] = [Brew + "/opt/libuv/lib/libuv.1.dylib", Brew + "/opt/openssl-tools/lib/libx.dylib"];
        disk.Real[Brew + "/opt/libuv/lib/libuv.1.dylib"] = Brew + "/Cellar/libuv/1.51.0/lib/libuv.1.dylib";
        disk.Real[Brew + "/opt/openssl-tools/lib/libx.dylib"] = Brew + "/Cellar/openssl-tools/1.0/lib/libx.dylib";
        disk.Dirs.Add(Brew + "/etc/libuv");
        disk.Dirs.Add(Brew + "/etc/openssl-tools");

        var found = disk.Detect();

        Assert.Equal([NodeKeg, Brew + "/Cellar/libuv/1.51.0", Brew + "/Cellar/openssl-tools/1.0"], found.ReadOnly);
    }

    // ---- The compiled request.

    private static (List<string> Added, List<string> Problems) Compile(HostToolSet tools, TargetOs os = TargetOs.MacOS, Func<string, string>? canonicalize = null)
    {
        var bare = PolicyFixtures.Run(os, CredentialMode.ClaudeGatewaySignIn);
        var run = bare with { Layout = bare.Layout with { HostToolLinks = tools.Links } };
        var c = SandboxRequestCompiler.Compile(PolicyFixtures.Global, null, null, run, canonicalize);
        var ro = c.Request["filesystem"]!["readonlyPaths"]!.AsArray().Select(e => e!.GetValue<string>()).ToList();
        var before = SandboxRequestCompiler.Compile(PolicyFixtures.Global, null, null, bare, canonicalize)
            .Request["filesystem"]!["readonlyPaths"]!.AsArray().Select(e => e!.GetValue<string>()).ToList();
        return (ro.Except(before).ToList(), [.. SandboxRequestInvariants.Check(c, run, canonicalize)]);
    }

    [Theory]
    [InlineData(Brew)]
    [InlineData("/usr/local")]
    public void TheCompiledLinks_AreTheLinksUnresolved_NeverTheirKegsOrAnythingBroad(string prefix)
    {
        HostToolSet tools = new([], [], [prefix + "/opt/libuv", prefix + "/opt/openssl@3", prefix + "/opt/icu4c@77/"]);
        // A canonicaliser that would turn every opt link into its keg, and opt/prefix into themselves.
        string Canon(string p) => p.StartsWith(prefix + "/opt/", StringComparison.Ordinal) ? prefix + "/Cellar/" + p[(prefix.Length + 5)..].TrimEnd('/') + "/1.0" : p;

        var (added, problems) = Compile(tools, canonicalize: Canon);

        Assert.Equal([prefix + "/opt/libuv", prefix + "/opt/openssl@3", prefix + "/opt/icu4c@77"], added);
        Assert.DoesNotContain(added, a => a.Contains("/Cellar/", StringComparison.Ordinal));
        foreach (var broad in new[] { prefix + "/opt", prefix, "/usr/local", "/" })
            Assert.DoesNotContain(broad, added);
        Assert.Empty(problems);
    }

    [Fact]
    public void ALinkWithDotDot_IsCompiledLexicallyNormalised_AndALinkThatIsTheRoot_IsRefused()
    {
        var (added, _) = Compile(new HostToolSet([], [], [Brew + "/opt/x/../libuv"]));
        Assert.Equal([Brew + "/opt/libuv"], added);
        Assert.ThrowsAny<ArgumentException>(() => Compile(new HostToolSet([], [], [Brew + "/opt/../../.."])));
    }

    [Theory]
    [InlineData(TargetOs.Linux)]
    [InlineData(TargetOs.Windows)]
    public void LinksAreIgnoredOffMacOS(TargetOs os)
    {
        var (added, problems) = Compile(new HostToolSet([], [], [Brew + "/opt/libuv", "/"]), os);
        Assert.Empty(added);
        Assert.Empty(problems);
    }
}
