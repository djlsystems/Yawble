using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Xunit;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// The tool detection's realPath follows a link in ANY component of a path, as realpath(3) does: Homebrew's load commands
/// (/opt/homebrew/opt/libuv/lib/libuv.1.dylib) are real files reached through the opt/&lt;formula&gt; folder link, so a
/// resolver of the last component only left them unresolved and no library keg, opt link or OpenSSL folder was granted.
/// Null still means "no link on the way" (resolved == path) or "cannot be resolved".
/// </summary>
public sealed class HostToolsRealPathTests
{
    private const string Brew = "/opt/homebrew";
    private const string App = "/Users/a/Library/Application Support/Yawble";
    private const string Home = "/Users/a";

    /// <summary>
    /// A fake realpath(3) over a disk of folder links: each link (a whole path component) is replaced by its target,
    /// repeatedly, the way the kernel walks a path; a real file comes back as itself, a missing one as null.
    /// </summary>
    private sealed class FakeRealpath(Dictionary<string, string> links, HashSet<string> real)
    {
        public List<string> Asked { get; } = [];

        public string? Resolve(string path)
        {
            Asked.Add(path);
            var p = path;
            for (var hops = 0; hops < 40; hops++)
            {
                var link = links.Keys.Where(l => p == l || p.StartsWith(l + "/", StringComparison.Ordinal))
                    .OrderByDescending(l => l.Length).FirstOrDefault();
                if (link is null) return real.Contains(p) ? p : null;
                p = links[link] + p[link.Length..];
            }
            return null; // a loop: ELOOP
        }
    }

    private static FakeRealpath Homebrew() => new(
        new()
        {
            [Brew + "/bin/node"] = Brew + "/Cellar/node@22/22.22.0/bin/node",
            [Brew + "/opt/libuv"] = Brew + "/Cellar/libuv/1.51.0",
            [Brew + "/opt/openssl@3"] = Brew + "/Cellar/openssl@3/3.5.0",
            [Brew + "/etc/openssl@3/cert.pem"] = Brew + "/etc/ca-certificates/cert.pem",
        },
        [
            Brew + "/Cellar/node@22/22.22.0/bin/node",
            Brew + "/Cellar/libuv/1.51.0/lib/libuv.1.dylib",
            Brew + "/Cellar/openssl@3/3.5.0/lib/libssl.3.dylib",
            Brew + "/Cellar/openssl@3/3.5.0/lib/libcrypto.3.dylib",
            Brew + "/etc/openssl@3",
            Brew + "/etc/ca-certificates/cert.pem",
        ]);

    [Fact]
    public void AFileUnderALinkedFolder_ResolvesToItsKegPath()
    {
        var disk = Homebrew();

        Assert.Equal(Brew + "/Cellar/libuv/1.51.0/lib/libuv.1.dylib",
            HostTools.LinkedPath(Brew + "/opt/libuv/lib/libuv.1.dylib", disk.Resolve, windows: false));
        Assert.Equal(Brew + "/Cellar/node@22/22.22.0/bin/node", HostTools.LinkedPath(Brew + "/bin/node", disk.Resolve, windows: false));
    }

    [Fact]
    public void APathWithNoLinkOnTheWay_OrOneThatCannotBeResolved_IsNull()
    {
        var disk = Homebrew();

        Assert.Null(HostTools.LinkedPath(Brew + "/Cellar/libuv/1.51.0/lib/libuv.1.dylib", disk.Resolve, windows: false));
        Assert.Null(HostTools.LinkedPath(Brew + "/opt/zlib/lib/libz.1.dylib", disk.Resolve, windows: false));
        Assert.Null(HostTools.LinkedPath("/x", _ => throw new DllNotFoundException(), windows: false)); // no libc: the last link only
    }

    [Fact]
    public void OnWindows_TheResolverIsNeverCalled()
    {
        // A path that exists on no real disk: on Windows LinkedPath falls back to the real disk, and a Mac with Homebrew
        // really has /opt/homebrew/opt/libuv.
        const string nowhere = "/yawble-no-such-folder/opt/libuv";
        var disk = new FakeRealpath(new() { [nowhere] = "/yawble-no-such-folder/Cellar/libuv/1.51.0" },
            ["/yawble-no-such-folder/Cellar/libuv/1.51.0/lib/libuv.1.dylib"]);

        Assert.Null(HostTools.LinkedPath(nowhere + "/lib/libuv.1.dylib", disk.Resolve, windows: true));
        Assert.Empty(disk.Asked);
    }

    [Fact]
    public void DetectMacTools_OnARealpathShapedDisk_GrantsTheLibraryKegs_TheOptLinks_AndOpenSslsFolders()
    {
        var disk = Homebrew();
        IReadOnlyList<string> Loads(string program) => program switch
        {
            Brew + "/Cellar/node@22/22.22.0/bin/node" =>
                [Brew + "/opt/libuv/lib/libuv.1.dylib", Brew + "/opt/openssl@3/lib/libssl.3.dylib", "/usr/lib/libSystem.B.dylib"],
            Brew + "/Cellar/openssl@3/3.5.0/lib/libssl.3.dylib" => [Brew + "/opt/openssl@3/lib/libcrypto.3.dylib"],
            _ => [],
        };
        bool Exists(string p) => p == Brew + "/bin/node" || p == Brew + "/etc/openssl@3/cert.pem";

        var found = HostTools.DetectMacTools(App, [Brew + "/bin"], Home, Exists,
            p => HostTools.LinkedPath(p, disk.Resolve, windows: false), p => p == Brew + "/etc/openssl@3", Loads);

        Assert.Equal([Brew + "/Cellar/node@22/22.22.0/bin"], found.PathFolders);
        Assert.Equal(
        [
            Brew + "/Cellar/node@22/22.22.0", Brew + "/Cellar/libuv/1.51.0", Brew + "/Cellar/openssl@3/3.5.0",
            Brew + "/etc/openssl@3", Brew + "/etc/ca-certificates",
        ], found.ReadOnly);
        Assert.Equal([Brew + "/opt/libuv", Brew + "/opt/openssl@3"], found.Links);
    }

    [Fact]
    public void DetectLinuxTools_WithAHomeUnderALinkedFolder_NeverGrantsTheHomeOrItsDotLocalByTheirRealPath()
    {
        // /home is a link to /var/home (Fedora Silverblue): realpath gives every home path as /var/home/a/...
        var disk = new FakeRealpath(new() { ["/home"] = "/var/home" },
            ["/var/home/a", "/var/home/a/bin/node", "/var/home/a/.local/bin/node", "/var/home/a/.local/node/bin/node"]);
        string? Real(string p) => HostTools.LinkedPath(p, disk.Resolve, windows: false);
        HostToolSet Detect(params string[] folders) => HostTools.DetectLinuxTools("/home/a/.local/share/yawble", folders, "/home/a",
            p => disk.Resolve(p) is not null, Real, _ => new Version(22, 11, 0), _ => false);

        // ~/bin/node: its prefix is the home itself, by its real path: never granted, only the program file.
        Assert.Equal(["/var/home/a/bin/node"], Detect("/home/a/bin").ReadOnly);
        // ~/.local/bin/node: ~/.local holds more than Node.js: only the program file.
        Assert.Equal(["/var/home/a/.local/bin/node"], Detect("/home/a/.local/bin").ReadOnly);
        // ~/.local/node: its own prefix, by its real path.
        Assert.Equal(["/var/home/a/.local/node"], Detect("/home/a/.local/node/bin").ReadOnly);
    }

    [Fact]
    public void DetectLinuxTools_WithASharedFolderThatIsALink_NeverGrantsItWholeByItsRealPath()
    {
        // ~/.local, ~/.nvm/versions/node and /usr/local each a link to another disk: realpath gives a node in them by the
        // target's path, whose prefix is the shared folder itself.
        var disk = new FakeRealpath(
            new()
            {
                ["/home/a/.local"] = "/data/local",
                ["/home/a/.nvm"] = "/data/nvm",
                ["/home/a/.volta/tools/image/node"] = "/data/volta-node",
                ["/usr/local"] = "/data/usrlocal",
                ["/opt/n"] = "/data/n",
            },
            [
                "/home/a", "/data/local", "/data/local/share", "/data/nvm", "/data/nvm/versions", "/data/nvm/versions/node",
                "/data/volta-node", "/data/usrlocal", "/data/n",
                "/data/local/bin/node", "/data/nvm/versions/node/bin/node", "/data/volta-node/bin/node", "/data/usrlocal/bin/node",
                "/data/local/node/bin/node", "/data/n/bin/node",
            ]);
        string? Real(string p) => HostTools.LinkedPath(p, disk.Resolve, windows: false);
        HostToolSet Detect(string folder) => HostTools.DetectLinuxTools("/home/a/.local/share/yawble", [folder], "/home/a",
            p => disk.Resolve(p) is not null, Real, _ => new Version(22, 11, 0), _ => false);

        Assert.Equal(["/data/local/bin/node"], Detect("/home/a/.local/bin").ReadOnly);
        Assert.Equal(["/data/local/bin"], Detect("/home/a/.local/bin").PathFolders);
        Assert.Equal(["/data/nvm/versions/node/bin/node"], Detect("/home/a/.nvm/versions/node/bin").ReadOnly);
        Assert.Equal(["/data/volta-node/bin/node"], Detect("/home/a/.volta/tools/image/node/bin").ReadOnly);
        Assert.Equal(["/data/usrlocal/bin/node"], Detect("/usr/local/bin").ReadOnly);
        // A Node.js's own prefix under a linked ~/.local, or itself a link, is still granted as that prefix.
        Assert.Equal(["/data/local/node"], Detect("/home/a/.local/node/bin").ReadOnly);
        Assert.Equal(["/data/n"], Detect("/opt/n/bin").ReadOnly);
    }

    [Fact]
    public void OnTheRealDisk_AFileInASymlinkedFolder_ResolvesThroughIt()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("realpath(3) is macOS and Linux only");
        var root = Path.Combine(TestTemp.Root, "rp-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var keg = Path.Combine(root, "Cellar", "libuv", "1.51.0", "lib");
            Directory.CreateDirectory(keg);
            File.WriteAllText(Path.Combine(keg, "libuv.1.dylib"), "");
            Directory.CreateDirectory(Path.Combine(root, "opt"));
            Directory.CreateSymbolicLink(Path.Combine(root, "opt", "libuv"), Path.Combine(root, "Cellar", "libuv", "1.51.0"));
            var realRoot = UnixRealPath.Resolve(root)!; // /tmp may itself be a link (/private/tmp on macOS)

            Assert.Equal(realRoot + "/Cellar/libuv/1.51.0/lib/libuv.1.dylib", HostTools.RealPath(root + "/opt/libuv/lib/libuv.1.dylib"));
            Assert.Null(HostTools.RealPath(realRoot + "/Cellar/libuv/1.51.0/lib/libuv.1.dylib"));
            Assert.Null(HostTools.RealPath(realRoot + "/opt/zlib/lib/libz.1.dylib"));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }
}
