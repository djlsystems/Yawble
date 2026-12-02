using Yawble.Core.Launch;
using Xunit;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// Bypass inputs for the tool detection now that realPath follows a link in any component (realpath(3)): links to the
/// root, the home, /usr/local, a loop, an unresolvable link, a home under a linked /home, and a linked ~/.local. The home
/// and ~/.local are never granted whole, whichever way the path is reached.
/// </summary>
public sealed class HostToolsRealPathVerifyTests
{
    private const string Brew = "/opt/homebrew";
    private const string MacApp = "/Users/a/Library/Application Support/Yawble";
    private const string MacHome = "/Users/a";

    /// <summary>A realpath(3)-shaped fake: each link component replaced by its target, again and again; a loop or a missing file is null.</summary>
    private static Func<string, string?> Realpath(Dictionary<string, string> links, IEnumerable<string> real)
    {
        var files = new HashSet<string>(real, StringComparer.Ordinal);
        return path =>
        {
            var p = path;
            for (var hops = 0; hops < 40; hops++)
            {
                var link = links.Keys.Where(l => p == l || p.StartsWith(l + "/", StringComparison.Ordinal))
                    .OrderByDescending(l => l.Length).FirstOrDefault();
                if (link is null)
                {
                    if (files.Contains(p) || files.Any(f => f.StartsWith(p + "/", StringComparison.Ordinal))) return p;
                    return null;
                }
                var target = links[link];
                p = (target == "/" ? "" : target) + p[link.Length..];
                if (p.Length == 0) p = "/";
            }
            return null;
        };
    }

    private static HostToolSet Mac(Dictionary<string, string> links, string[] real)
    {
        var resolve = Realpath(links, real);
        string? Real(string p) => HostTools.LinkedPath(p, resolve, windows: false);
        IReadOnlyList<string> Loads(string program) => program == Brew + "/Cellar/node@22/22.22.0/bin/node"
            ? [Brew + "/opt/libuv/lib/libuv.1.dylib", Brew + "/opt/openssl@3/lib/libssl.3.dylib"]
            : [];
        return HostTools.DetectMacTools(MacApp, [Brew + "/bin"], MacHome, p => resolve(p) is not null, Real,
            p => resolve(p) is not null, Loads);
    }

    private static readonly string[] Node = [Brew + "/Cellar/node@22/22.22.0/bin/node"];

    private static void NeverWhole(HostToolSet set, params string[] forbidden)
    {
        foreach (var g in set.ReadOnly.Concat(set.Links).Concat(set.PathFolders))
        {
            Assert.NotEqual("/", g);
            foreach (var f in forbidden)
                Assert.False(f == g || f.StartsWith(g.TrimEnd('/') + "/", StringComparison.Ordinal), $"{g} grants {f} whole");
        }
    }

    [Theory]
    [InlineData("/")]
    [InlineData(MacHome)]
    [InlineData("/usr/local")]
    [InlineData(MacApp)]
    [InlineData(Brew)]
    [InlineData(Brew + "/opt")]
    public void Mac_AnOptLinkToABroadFolder_GivesNoKegLinkOrGrant(string target)
    {
        var set = Mac(new()
        {
            [Brew + "/bin/node"] = Node[0],
            [Brew + "/opt/libuv"] = target,
            [Brew + "/opt/openssl@3"] = target,
        }, [.. Node, target + "/lib/libuv.1.dylib", target + "/lib/libssl.3.dylib"]);

        Assert.Equal([Brew + "/Cellar/node@22/22.22.0"], set.ReadOnly);
        Assert.Empty(set.Links);
        NeverWhole(set, "/", MacHome, "/usr/local", MacApp, Brew);
    }

    [Theory]
    [InlineData("/")]
    [InlineData(MacHome)]
    [InlineData("/usr/local")]
    public void Mac_ANodeLinkToABroadFolder_NeverGrantsIt(string target)
    {
        var set = Mac(new() { [Brew + "/bin"] = target }, [target + "/node"]);

        NeverWhole(set, "/", MacHome, "/usr/local", MacApp, Brew);
    }

    [Fact]
    public void Mac_ALoopOrAnUnresolvableOptLink_GivesNoKegOrLink()
    {
        var loop = Mac(new()
        {
            [Brew + "/bin/node"] = Node[0],
            [Brew + "/opt/libuv"] = Brew + "/opt/libuv2",
            [Brew + "/opt/libuv2"] = Brew + "/opt/libuv",
            [Brew + "/opt/openssl@3"] = Brew + "/Cellar/openssl@3/gone",
        }, Node);

        Assert.Equal([Brew + "/Cellar/node@22/22.22.0"], loop.ReadOnly);
        Assert.Empty(loop.Links);
    }

    [Fact]
    public void Mac_ALoopingNodeLink_FindsNothing()
    {
        var set = Mac(new() { [Brew + "/bin/node"] = Brew + "/bin/node2", [Brew + "/bin/node2"] = Brew + "/bin/node" }, []);

        Assert.Empty(set.ReadOnly);
        Assert.Empty(set.PathFolders);
    }

    private static HostToolSet Linux(Dictionary<string, string> links, string[] real, string folder, string home = "/home/a")
    {
        var resolve = Realpath(links, real);
        string? Real(string p) => HostTools.LinkedPath(p, resolve, windows: false);
        return HostTools.DetectLinuxTools(home + "/.local/share/yawble", [folder], home, p => resolve(p) is not null, Real,
            _ => new Version(22, 11, 0), _ => false);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/home/a")]
    [InlineData("/usr/local")]
    [InlineData("/home/a/.local")]
    public void Linux_ANodeFolderLinkToABroadFolder_NeverGrantsIt(string target)
    {
        var set = Linux(new() { ["/home/a/.local/node"] = target }, [target + "/bin/node", "/home/a/.local/share/yawble"],
            "/home/a/.local/node/bin");

        NeverWhole(set, "/", "/home/a", "/usr/local", "/home/a/.local");
    }

    [Fact]
    public void Linux_ALoopOrAnUnresolvableNodeLink_FindsNothing()
    {
        Assert.Empty(Linux(new() { ["/opt/n/bin/node"] = "/opt/n/bin/n2", ["/opt/n/bin/n2"] = "/opt/n/bin/node" }, [], "/opt/n/bin").ReadOnly);
        Assert.Empty(Linux(new() { ["/opt/n/bin/node"] = "/gone/bin/node" }, [], "/opt/n/bin").ReadOnly);
    }

    [Fact]
    public void Linux_AHomeUnderALinkedHome_NeverGrantsTheHomeOrDotLocal()
    {
        var links = new Dictionary<string, string> { ["/home"] = "/var/home" };
        string[] real = ["/var/home/a/bin/node", "/var/home/a/.local/bin/node", "/var/home/a/.local/share/fnm/node-versions/v22/installation/bin/node"];

        foreach (var folder in new[] { "/home/a/bin", "/home/a/.local/bin", "/var/home/a/bin", "/var/home/a/.local/bin" })
            NeverWhole(Linux(links, real, folder), "/home/a", "/var/home/a", "/home/a/.local", "/var/home/a/.local");
        Assert.Equal(["/var/home/a/.local/share/fnm/node-versions/v22/installation"],
            Linux(links, real, "/home/a/.local/share/fnm/node-versions/v22/installation/bin").ReadOnly);
    }

    /// <summary>
    /// ~/.local itself a link (a dotfile manager, or moved to another disk): realpath gives ~/.local/bin/node as
    /// /data/local/bin/node, whose prefix /data/local IS ~/.local. Before realpath, the last-link resolver left the path
    /// as given, and ~/.local was in the shared list, so only the program file was granted.
    /// </summary>
    [Fact]
    public void Linux_ALinkedDotLocal_IsNeverGrantedWhole()
    {
        var set = Linux(new() { ["/home/a/.local"] = "/data/local" }, ["/data/local/bin/node", "/data/local/share/keyrings/login.keyring"],
            "/home/a/.local/bin");

        NeverWhole(set, "/data/local/share/keyrings/login.keyring", "/home/a/.local");
    }

    /// <summary>
    /// The shared list after links: a shared folder (~/.nvm, nvm's versions/node, Volta's image folder, /usr/local,
    /// ~/.config, ~/.local) linked to a broad folder (the root, the home, /data): a node right in it (prefix = the shared
    /// folder) never grants the target, the home or the root; a version folder below it is still granted as itself.
    /// </summary>
    [Theory]
    [InlineData("/home/a/.nvm", "/")]
    [InlineData("/home/a/.nvm", "/home/a")]
    [InlineData("/home/a/.nvm", "/data")]
    [InlineData("/home/a/.nvm/versions/node", "/")]
    [InlineData("/home/a/.nvm/versions/node", "/home/a")]
    [InlineData("/home/a/.nvm/versions/node", "/data")]
    [InlineData("/home/a/.volta/tools/image/node", "/")]
    [InlineData("/home/a/.volta/tools/image/node", "/home/a")]
    [InlineData("/home/a/.volta/tools/image/node", "/data")]
    [InlineData("/usr/local", "/")]
    [InlineData("/usr/local", "/home/a")]
    [InlineData("/usr/local", "/data")]
    [InlineData("/home/a/.config", "/")]
    [InlineData("/home/a/.config", "/home/a")]
    [InlineData("/home/a/.config", "/data")]
    [InlineData("/home/a/.local", "/home/a")]
    [InlineData("/home/a/.local", "/data")]
    public void Linux_ASharedFolderLinkedToABroadFolder_NeverGrantsIt(string shared, string target)
    {
        var inTarget = target == "/" ? "" : target;
        var links = new Dictionary<string, string> { [shared] = target };
        string[] real = [inTarget + "/bin/node", inTarget + "/v22/bin/node", inTarget + "/secret.txt", "/home/a/.local/share/yawble"];

        NeverWhole(Linux(links, real, shared + "/bin"), "/", "/home/a", target, inTarget + "/secret.txt", shared);
        var version = Linux(links, real, shared + "/v22/bin");
        NeverWhole(version, "/", "/home/a", target, inTarget + "/secret.txt", shared);
        // The version folder under it is a Node.js's own prefix: still granted, by its real path (unless that is the app's root).
        if (target != "/home/a" || shared != "/home/a/.local")
            Assert.Equal([inTarget + "/v22"], version.ReadOnly);
    }

    /// <summary>A Node.js whose own prefix is a link (~/.local/node, an nvm version, /opt/n) is granted as its real prefix.</summary>
    [Fact]
    public void Linux_ANodeWhosePrefixIsALink_IsStillGranted()
    {
        Assert.Equal(["/data/node"], Linux(new() { ["/home/a/.local/node"] = "/data/node" }, ["/data/node/bin/node"],
            "/home/a/.local/node/bin").ReadOnly);
        Assert.Equal(["/data/v22"], Linux(new() { ["/home/a/.nvm/versions/node/v22"] = "/data/v22" }, ["/data/v22/bin/node"],
            "/home/a/.nvm/versions/node/v22/bin").ReadOnly);
        Assert.Equal(["/data/nvm/versions/node/v22"], Linux(new() { ["/home/a/.nvm"] = "/data/nvm" },
            ["/data/nvm/versions/node/v22/bin/node"], "/home/a/.nvm/versions/node/v22/bin").ReadOnly);
        Assert.Equal(["/data/n"], Linux(new() { ["/opt/n"] = "/data/n" }, ["/data/n/bin/node"], "/opt/n/bin").ReadOnly);
    }
}