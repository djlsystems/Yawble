using System.Text.Json.Nodes;
using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Tests.Launch;
using Xunit;

namespace Yawble.Core.Tests.Policy;

/// <summary>
/// Sandbox 1.1.0 refuses to start on Linux and macOS when a denied path is a dangling link or a loop.
/// Before the request is built every denied path is walked with an lstat-like look at the host (DeniedLinks): a real
/// path or a plain missing one is kept as given, a dangling link is denied as its would-be target, a loop is left out,
/// and each change is logged. The host is a fake disk whose lstat follows a link in ANY earlier component, as the OS does.
/// </summary>
public class DeniedLinkTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A fake disk: folders and files that are there, and links with their targets as written.</summary>
    private sealed class FakeDisk
    {
        private readonly HashSet<string> present = new(StringComparer.Ordinal) { "/" };
        private readonly Dictionary<string, string> links = new(StringComparer.Ordinal);

        public List<string> Asked { get; } = [];

        public FakeDisk Folder(string path)
        {
            for (var p = path; p != "/"; p = Parent(p)) present.Add(p);
            return this;
        }

        public FakeDisk Link(string path, string target)
        {
            Folder(Parent(path));
            links[path] = target;
            return this;
        }

        /// <summary>lstat(2): every component but the last is followed (realpath-like); the last is looked at as it is.</summary>
        public PathEntry Lstat(string path)
        {
            Asked.Add(path);
            if (path == "/") return PathEntry.Present;
            var name = path.TrimEnd('/');
            var parent = Real(Parent(name));
            if (parent is null) return PathEntry.Missing;
            var full = (parent == "/" ? "" : parent) + "/" + name[(name.LastIndexOf('/') + 1)..];
            if (links.TryGetValue(full, out var target)) return PathEntry.LinkTo(target);
            return present.Contains(full) ? PathEntry.Present : PathEntry.Missing;
        }

        /// <summary>realpath(3) on the fake disk: null when missing, dangling or a loop.</summary>
        public string? Real(string path)
        {
            var current = "/";
            var pending = path.Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
            var hops = 0;
            while (pending.Count > 0)
            {
                var part = pending[0];
                pending.RemoveAt(0);
                if (part == ".") continue;
                if (part == "..") { current = Parent(current); continue; }
                var next = (current == "/" ? "" : current) + "/" + part;
                if (links.TryGetValue(next, out var t))
                {
                    if (++hops > 40) return null;
                    if (t.StartsWith('/')) current = "/";
                    pending.InsertRange(0, t.Split('/', StringSplitOptions.RemoveEmptyEntries));
                    continue;
                }
                if (!present.Contains(next)) return null;
                current = next;
            }
            return current;
        }

        private static string Parent(string p)
        {
            var i = p.TrimEnd('/').LastIndexOf('/');
            return i <= 0 ? "/" : p[..i];
        }
    }

    private static List<string> Denied(CompiledRun compiled) =>
        compiled.Request["filesystem"]!["deniedPaths"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();

    private static CompiledRun Compile(TargetOs os, FakeDisk disk, GlobalPolicy? global = null)
    {
        var run = PolicyFixtures.Run(os, CredentialMode.ClaudeSubscription) with { DeniedLstat = disk.Lstat };
        return SandboxRequestCompiler.Compile(global ?? PolicyFixtures.Global, null, null, run);
    }

    private static FakeDisk AliceHome() => new FakeDisk().Folder("/home/alice/.local/share/yawble/data").Folder("/home/alice/dotfiles");

    [Fact]
    public void ADanglingLinkIsDeniedAsItsWouldBeTarget()
    {
        // ~/.ssh -> dotfiles/ssh (relative), and dotfiles has no ssh folder.
        var disk = AliceHome().Link("/home/alice/.ssh", "dotfiles/ssh");
        Assert.Equal(("/home/alice/dotfiles/ssh", "a dangling link"), DeniedLinks.Check("/home/alice/.ssh", disk.Lstat));

        var compiled = Compile(TargetOs.Linux, disk);
        var denied = Denied(compiled);
        Assert.Contains("/home/alice/dotfiles/ssh", denied);
        Assert.DoesNotContain("/home/alice/.ssh", denied);
        var change = Assert.Single(compiled.DeniedChanges);
        Assert.Equal(new DeniedPathChange("/home/alice/.ssh", "/home/alice/dotfiles/ssh", "a dangling link"), change);
        Assert.Equal("denied path /home/alice/.ssh is a dangling link: /home/alice/dotfiles/ssh is denied in its place", change.Describe());
        Assert.Empty(SandboxRequestInvariants.Check(compiled, PolicyFixtures.Run(TargetOs.Linux, CredentialMode.ClaudeSubscription)));

        // An implicit denial (the CLI's ~/.claude) too, with an absolute target through another dangling link.
        disk.Link("/home/alice/.claude", "/home/alice/dotfiles/claude").Link("/home/alice/dotfiles/claude", "/mnt/usb/claude");
        compiled = Compile(TargetOs.Linux, disk);
        Assert.Contains("/mnt/usb/claude", Denied(compiled));
        Assert.DoesNotContain("/home/alice/.claude", Denied(compiled));
        Assert.Contains(compiled.DeniedChanges, c => c is { Given: "/home/alice/.claude", Emitted: "/mnt/usb/claude" });
    }

    [Fact]
    public void ATwoLinkLoopIsLeftOutAndLogged()
    {
        var disk = AliceHome().Link("/home/alice/.aws", "/home/alice/.aws2").Link("/home/alice/.aws2", ".aws");
        var (emitted, why) = DeniedLinks.Check("/home/alice/.aws", disk.Lstat);
        Assert.Null(emitted);
        Assert.Contains("loop", why);

        // A loop on an implicit denial (~/.claude) as well: the invariants accept it only as listed.
        disk.Link("/home/alice/.claude", "/home/alice/.claude");
        var compiled = Compile(TargetOs.Linux, disk);
        var denied = Denied(compiled);
        Assert.DoesNotContain("/home/alice/.aws", denied);
        Assert.DoesNotContain("/home/alice/.aws2", denied);
        Assert.DoesNotContain("/home/alice/.claude", denied);
        Assert.Contains(compiled.DeniedChanges, c => c is { Given: "/home/alice/.aws", Emitted: null });
        Assert.Contains(compiled.DeniedChanges, c => c is { Given: "/home/alice/.claude", Emitted: null });
        Assert.StartsWith("denied path /home/alice/.aws is a link loop", compiled.DeniedChanges.First(c => c.Given == "/home/alice/.aws").Describe());
        Assert.EndsWith("it is left out of the request", compiled.DeniedChanges.First(c => c.Given == "/home/alice/.aws").Describe());
        // The rest of the list is untouched.
        Assert.Contains("/home/alice/.config/gh", denied);
        Assert.Contains("/home/alice/.local/share/yawble/data", denied);
    }

    [Fact]
    public void ALinkToAMissingFolderUnderALinkedHomeIsDeniedAtItsRealPlace()
    {
        // /home/alice is a link to /data/alice; ~/.aws -> /home/alice/vault/aws, and vault is missing. Every component
        // is followed, the linked home too: the would-be target is under the real home.
        var disk = new FakeDisk().Folder("/data/alice/.local/share/yawble/data").Link("/home/alice", "/data/alice")
            .Link("/data/alice/.aws", "/home/alice/vault/aws");
        Assert.Equal(("/data/alice/vault/aws", "a dangling link"), DeniedLinks.Check("/home/alice/.aws", disk.Lstat));

        // A dangling link as a missing ANCESTOR of the denied path (~/.config -> /gone/config, /gone missing): the
        // denied ~/.config/gh is denied at its would-be place, never left open.
        disk.Link("/data/alice/.config", "/gone/config");
        Assert.Equal(("/gone/config/gh", "a dangling link"), DeniedLinks.Check("/home/alice/.config/gh", disk.Lstat));

        var compiled = Compile(TargetOs.Linux, disk);
        var denied = Denied(compiled);
        Assert.Contains("/data/alice/vault/aws", denied);
        Assert.Contains("/gone/config/gh", denied);
        Assert.DoesNotContain("/home/alice/.aws", denied);
        Assert.DoesNotContain("/home/alice/.config/gh", denied);
        // A real folder reached through the linked home and a plain missing one are kept as given.
        Assert.Contains("/home/alice/.local/share/yawble/data", denied);
        Assert.Contains("/home/alice/Music", denied);
        Assert.DoesNotContain(compiled.DeniedChanges, c => c.Given is "/home/alice/Music" or "/home/alice/.local/share/yawble/data");
    }

    [Fact]
    public void ALinkThatBecomesValidLaterIsDeniedAsGivenFromTheNextRequestAndItsTargetStaysDeniedInTheFirst()
    {
        var disk = AliceHome().Link("/home/alice/.ssh", "/home/alice/dotfiles/ssh");
        var first = Compile(TargetOs.Linux, disk);
        Assert.Contains("/home/alice/dotfiles/ssh", Denied(first));

        // The person mends the link during the run: the first run's request still denies the target, which is the
        // place the link now leads to, so the run cannot read it through either name.
        disk.Folder("/home/alice/dotfiles/ssh");
        Assert.Contains("/home/alice/dotfiles/ssh", Denied(first));
        Assert.Equal("/home/alice/dotfiles/ssh", disk.Real("/home/alice/.ssh"));

        // The next request denies the link as given (the sandbox resolves it itself), and logs nothing.
        var next = Compile(TargetOs.Linux, disk);
        Assert.Contains("/home/alice/.ssh", Denied(next));
        Assert.DoesNotContain("/home/alice/dotfiles/ssh", Denied(next));
        Assert.Empty(next.DeniedChanges);
    }

    [Fact]
    public void ARealFolderAndAPlainMissingPathAreKeptAsGiven()
    {
        var disk = AliceHome().Folder("/home/alice/.ssh");
        Assert.Equal(("/home/alice/.ssh", (string?)null), DeniedLinks.Check("/home/alice/.ssh", disk.Lstat));
        Assert.Equal(("/home/alice/Videos", (string?)null), DeniedLinks.Check("/home/alice/Videos", disk.Lstat));
        // A missing name under a valid link is a plain missing path: kept as given (1.1.0 resolves the link itself).
        disk.Link("/home/alice/.config", "/home/alice/dotfiles");
        Assert.Equal(("/home/alice/.config/gh", (string?)null), DeniedLinks.Check("/home/alice/.config/gh", disk.Lstat));
        // A valid link is kept as given.
        disk.Folder("/srv/keys").Link("/home/alice/.aws", "/srv/keys");
        Assert.Equal(("/home/alice/.aws", (string?)null), DeniedLinks.Check("/home/alice/.aws", disk.Lstat));

        var plain = Compile(TargetOs.Linux, disk);
        var without = SandboxRequestCompiler.Compile(PolicyFixtures.Global, null, null, PolicyFixtures.Run(TargetOs.Linux, CredentialMode.ClaudeSubscription));
        Assert.Equal(Denied(without), Denied(plain));
        Assert.Empty(plain.DeniedChanges);
    }

    [Fact]
    public void ATrailingSlashIsNeverStrippedFromAKeptPathAndDoesNotHideADanglingLink()
    {
        var disk = AliceHome().Folder("/home/alice/real").Link("/home/alice/.ssh", "dotfiles/ssh");
        // lstat("<link>/") would follow the link: the walk looks at the link itself and still finds it dangling.
        // The trailing slash is kept on the rewritten path too, as on a kept one.
        Assert.Equal(("/home/alice/dotfiles/ssh/", "a dangling link"), DeniedLinks.Check("/home/alice/.ssh/", disk.Lstat));
        disk.Link("/home/alice/.vault", "/vault/ssh");
        Assert.Equal(("/vault/ssh/", "a dangling link"), DeniedLinks.Check("/home/alice/.vault/", disk.Lstat));
        Assert.Equal(("/vault/ssh", "a dangling link"), DeniedLinks.Check("/home/alice/.vault", disk.Lstat));
        Assert.Equal(("/home/alice/real/", (string?)null), DeniedLinks.Check("/home/alice/real/", disk.Lstat));
        Assert.Equal(("/home/alice/gone/", (string?)null), DeniedLinks.Check("/home/alice/gone/", disk.Lstat));
        var (kept, _) = DeniedLinks.Apply(["/home/alice/real/"], disk.Lstat, new PolicyPaths(TargetOs.Linux, "/home/alice"));
        Assert.Equal(["/home/alice/real/"], kept);

        // A policy denial written with a trailing slash on a dangling link: denied at its target, never as the link.
        var global = PolicyFixtures.Global with { Filesystem = PolicyFixtures.Global.Filesystem with { Denied = [.. PolicyFixtures.Global.Filesystem.Denied, "~/.gnupg/"] } };
        disk.Link("/home/alice/.gnupg", "/home/alice/dotfiles/gnupg");
        var denied = Denied(Compile(TargetOs.Linux, disk, global));
        Assert.Contains("/home/alice/dotfiles/gnupg", denied);
        Assert.DoesNotContain(denied, d => d.StartsWith("/home/alice/.gnupg", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("gone/..")]
    [InlineData("gone/../..")]
    [InlineData("/gone/..")]
    [InlineData("gone/../src/proj")]
    [InlineData("gone/../.local/share/yawble")]
    [InlineData("gone/../../../../x")]
    public void ADotDotAfterAMissingNameIsLeftOutNeverCollapsedByText(string target)
    {
        // ~/.ssh -> gone/.. with gone missing: collapsed by text it reaches a real folder (the home, /, a project, the app's
        // folder), but to the OS it is a dangling link (ENOENT at gone). No form of it exists to deny: left out and logged.
        var disk = AliceHome().Folder("/home/alice/src/proj").Link("/home/alice/.ssh", target);
        Assert.Null(disk.Real("/home/alice/.ssh"));
        var (emitted, why) = DeniedLinks.Check("/home/alice/.ssh", disk.Lstat);
        Assert.Null(emitted);
        Assert.StartsWith("a missing folder followed by ..", why);
        Assert.DoesNotContain("climbs above the root", why);

        var run = PolicyFixtures.Run(TargetOs.Linux, CredentialMode.ClaudeSubscription);
        var compiled = Compile(TargetOs.Linux, disk);
        var denied = Denied(compiled);
        Assert.DoesNotContain("/home/alice/.ssh", denied);
        Assert.DoesNotContain("/", denied);
        Assert.DoesNotContain("/home/alice", denied);
        Assert.DoesNotContain("/home/alice/src/proj", denied);
        Assert.DoesNotContain("/home/alice/.local/share/yawble", denied);
        Assert.DoesNotContain("/x", denied);
        var change = Assert.Single(compiled.DeniedChanges);
        Assert.Equal("/home/alice/.ssh", change.Given);
        Assert.Null(change.Emitted);
        Assert.StartsWith("denied path /home/alice/.ssh is a missing folder followed by ..", change.Describe());
        Assert.All(denied, d => Assert.True(DeniedLinks.IsNormal(d), d));
        Assert.Empty(SandboxRequestInvariants.Check(compiled, run));
    }

    [Theory]
    [InlineData("gone/./x", "/home/alice/gone/x")]
    [InlineData("gone/.", "/home/alice/gone")]
    [InlineData("./gone/./keys/.", "/home/alice/gone/keys")]
    public void ADotInADanglingTargetIsNeverEmitted(string target, string wouldBe)
    {
        var disk = AliceHome().Link("/home/alice/.ssh", target);
        Assert.Equal((wouldBe, "a dangling link"), DeniedLinks.Check("/home/alice/.ssh", disk.Lstat));
        Assert.Equal((wouldBe + "/", "a dangling link"), DeniedLinks.Check("/home/alice/.ssh/", disk.Lstat));

        var compiled = Compile(TargetOs.Linux, disk);
        var denied = Denied(compiled);
        Assert.Contains(wouldBe, denied);
        Assert.All(denied, d => Assert.True(DeniedLinks.IsNormal(d), d));
        Assert.Empty(SandboxRequestInvariants.Check(compiled, PolicyFixtures.Run(TargetOs.Linux, CredentialMode.ClaudeSubscription)));
    }

    [Fact]
    public void ADotDotAtTheRootStaysAtTheRoot()
    {
        // Through real folders, as the OS does: /home/alice/../../../../../x is /x.
        var disk = AliceHome().Link("/home/alice/.ssh", "../../../../../x").Link("/home/alice/.aws", "/../../aws");
        Assert.Null(disk.Real("/home/alice/.ssh"));
        Assert.Equal(("/x", "a dangling link"), DeniedLinks.Check("/home/alice/.ssh", disk.Lstat));
        Assert.Equal(("/aws", "a dangling link"), DeniedLinks.Check("/home/alice/.aws", disk.Lstat));
        // A real /x is then reached: the link is valid and kept as given.
        disk.Folder("/x");
        Assert.Equal("/x", disk.Real("/home/alice/.ssh"));
        Assert.Equal(("/home/alice/.ssh", (string?)null), DeniedLinks.Check("/home/alice/.ssh", disk.Lstat));

        // Through a missing name, the missing-folder rule applies, never "climbs above the root".
        disk.Link("/home/alice/.gnupg", "gone/../../../../x");
        var (emitted, why) = DeniedLinks.Check("/home/alice/.gnupg", disk.Lstat);
        Assert.Null(emitted);
        Assert.StartsWith("a missing folder followed by ..", why);
    }

    [Fact]
    public void AGivenPathNotInNormalFormIsEmittedNormal()
    {
        var disk = AliceHome().Folder("/home/alice/real").Link("/home/alice/.ssh", "dotfiles");
        Assert.Equal(("/home/alice/real", "a path not in normal form"), DeniedLinks.Check("/home/alice/dotfiles/../real", disk.Lstat));
        Assert.Equal(("/home/alice/real/", "a path not in normal form"), DeniedLinks.Check("/home/alice/./real//", disk.Lstat));
        // ".." after a link goes to the link's REAL parent: ~/.ssh/.. is /home/alice (dotfiles' parent), never collapsed by text.
        Assert.Equal(("/home/alice/missing", "a path not in normal form"), DeniedLinks.Check("/home/alice/.ssh/../missing", disk.Lstat));
        Assert.Equal(((string?)null, "a path not in normal form that resolves to the root"), DeniedLinks.Check("/home/../..", disk.Lstat));
        Assert.Null(DeniedLinks.Check("/home/alice/gone/../real", disk.Lstat).Emitted);
    }

    [Fact]
    public void ARewriteIsNeverTheRootTheHomeTheAppRootOrAGrant()
    {
        var paths = new PolicyPaths(TargetOs.Linux, "/home/alice");
        // A rewrite that would deny a grant (a missing grant folder): left out, logged.
        var disk = AliceHome().Link("/home/alice/.ssh", "/srv/grant");
        var (denied, changes) = DeniedLinks.Apply(["/home/alice/.ssh", "/home/alice/.aws/"], disk.Lstat, paths, ["/srv/grant", "/home/alice/.aws"]);
        Assert.DoesNotContain(denied, d => d.StartsWith("/srv", StringComparison.Ordinal));
        var change = Assert.Single(changes, c => c.Given == "/home/alice/.ssh");
        Assert.Null(change.Emitted);
        Assert.Contains("never denied", change.Why);
        // A kept path is never touched by this rule.
        Assert.Contains("/home/alice/.aws/", denied);
    }

    [Fact]
    public void TheInvariantsRefuseAnEmittedPathThatIsNotNormal()
    {
        var run = PolicyFixtures.Run(TargetOs.Linux, CredentialMode.ClaudeSubscription);
        var compiled = Compile(TargetOs.Linux, AliceHome());
        Assert.Empty(SandboxRequestInvariants.Check(compiled, run));
        foreach (var bad in new[] { "/home/alice/./x", "/home/alice/../x", "/home//alice/x", "/home/alice/x/.", "/home/alice/x/..", "home/alice/x", "//x" })
            foreach (var key in new[] { "deniedPaths", "readonlyPaths", "readwritePaths" })
            {
                var request = (JsonObject)compiled.Request.DeepClone();
                request["filesystem"]![key]!.AsArray().Add(bad);
                Assert.Contains(SandboxRequestInvariants.CheckRequest(request, run, null, compiled.DeniedChanges),
                    p => p.Contains($"filesystem.{key}: '{bad}' is not an absolute normal path", StringComparison.Ordinal));
            }
        // One trailing slash is normal.
        Assert.True(DeniedLinks.IsNormal("/home/alice/x/"));
        Assert.True(DeniedLinks.IsNormal("/"));

        // A listed rewrite to the root, the home or the app root: refused.
        foreach (var target in new[] { "/", "/home/alice", "/home/alice/" })
            Assert.Contains(SandboxRequestInvariants.CheckRequest(compiled.Request, run, null, [new DeniedPathChange("/home/alice/.ssh", target, "a dangling link")]),
                p => p.Contains($"rewritten to '{target}', which is never denied", StringComparison.Ordinal));
    }

    [Fact]
    public void MacOSIsWalkedTooAndADanglingKeychainsFolderStaysDenied()
    {
        var disk = new FakeDisk().Folder("/Users/alice/dotfiles").Folder("/Users/alice/Library")
            .Link("/Users/alice/.ssh", "dotfiles/ssh").Link("/Users/alice/Library/Keychains", "/Volumes/Vault/Keychains");
        var compiled = Compile(TargetOs.MacOS, disk);
        var denied = Denied(compiled);
        Assert.Contains("/Users/alice/dotfiles/ssh", denied);
        Assert.Contains("/Volumes/Vault/Keychains", denied);
        Assert.DoesNotContain("/Users/alice/.ssh", denied);
        Assert.DoesNotContain("/Users/alice/Library/Keychains", denied);
        Assert.Empty(SandboxRequestInvariants.Check(compiled, PolicyFixtures.Run(TargetOs.MacOS, CredentialMode.ClaudeSubscription)));

        // A request that lost the keychains' target is refused (SecurityServer is a Mach lookup).
        var request = (JsonObject)compiled.Request.DeepClone();
        var list = request["filesystem"]!["deniedPaths"]!.AsArray();
        list.Remove(list.First(n => n!.GetValue<string>() == "/Volumes/Vault/Keychains"));
        var problems = SandboxRequestInvariants.CheckRequest(request, PolicyFixtures.Run(TargetOs.MacOS, CredentialMode.ClaudeSubscription), null, compiled.DeniedChanges);
        Assert.Contains(problems, p => p.Contains("Library/Keychains"));
    }

    [Fact]
    public void WindowsIsUnchanged()
    {
        var everythingALoop = new Func<string, PathEntry>(p => PathEntry.LinkTo(p));
        var run = PolicyFixtures.Run(TargetOs.Windows, CredentialMode.ClaudeSubscription);
        var walked = SandboxRequestCompiler.Compile(PolicyFixtures.Global, null, null, run with { DeniedLstat = everythingALoop });
        var plain = SandboxRequestCompiler.Compile(PolicyFixtures.Global, null, null, run);
        Assert.Equal(plain.RequestJson, walked.RequestJson);
        Assert.Empty(walked.DeniedChanges);

        // A Windows request with a listed change is refused by the invariants.
        var forged = SandboxRequestInvariants.CheckRequest(plain.Request, run, null, [new DeniedPathChange(@"C:\Users\alice\.ssh", null, "a link loop")]);
        Assert.Contains(forged, p => p.Contains("never rewritten or left out on Windows"));
    }

    [Fact]
    public void TheInvariantsRequireARewrittenImplicitDenialInItsListedForm()
    {
        var disk = AliceHome().Link("/home/alice/.claude", "dotfiles/claude");
        var run = PolicyFixtures.Run(TargetOs.Linux, CredentialMode.ClaudeSubscription);
        var compiled = Compile(TargetOs.Linux, disk);
        Assert.Empty(SandboxRequestInvariants.Check(compiled, run));

        // The target missing from the request: refused.
        var request = (JsonObject)compiled.Request.DeepClone();
        var list = request["filesystem"]!["deniedPaths"]!.AsArray();
        list.Remove(list.First(n => n!.GetValue<string>() == "/home/alice/dotfiles/claude"));
        Assert.Contains(SandboxRequestInvariants.CheckRequest(request, run, null, compiled.DeniedChanges), p => p.Contains("/home/alice/dotfiles/claude"));
        // Without the compiler's list of changes the rewritten implicit denial is missing: refused.
        Assert.Contains(SandboxRequestInvariants.CheckRequest(compiled.Request, run), p => p.Contains("implicit denial '/home/alice/.claude'"));
        // A grant over the target: refused.
        var granted = (JsonObject)compiled.Request.DeepClone();
        granted["filesystem"]!["readonlyPaths"]!.AsArray().Add("/home/alice/dotfiles");
        Assert.Contains(SandboxRequestInvariants.CheckRequest(granted, run, null, compiled.DeniedChanges), p => p.Contains("overlaps '/home/alice/dotfiles/claude'"));
    }

    [Fact]
    public void TheHostLstatTellsADanglingLinkFromAMissingPath()
    {
        var root = Directory.CreateTempSubdirectory("denied-links-").FullName;
        try
        {
            var link = Path.Combine(root, "dangling");
            try { File.CreateSymbolicLink(link, Path.Combine(root, "nowhere")); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Assert.Skip("this host does not let the tests make a symbolic link: " + e.Message);
            }
            Assert.Equal(PathEntryKind.Link, DeniedLinks.HostLstat(link).Kind);
            Assert.Equal(Path.Combine(root, "nowhere"), DeniedLinks.HostLstat(link).Target);
            Assert.Equal(PathEntry.Missing, DeniedLinks.HostLstat(Path.Combine(root, "missing")));
            Assert.Equal(PathEntry.Present, DeniedLinks.HostLstat(root));
            File.WriteAllText(Path.Combine(root, "file"), "x");
            Assert.Equal(PathEntry.Present, DeniedLinks.HostLstat(Path.Combine(root, "file")));
            if (!OperatingSystem.IsWindows())
                Assert.Equal((Path.Combine(root, "nowhere"), "a dangling link"), DeniedLinks.Check(link, DeniedLinks.HostLstat));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task TheLauncherNamesEachRewrittenOrDroppedPathInItsLog()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the launcher builds a request for the host's own OS; Windows never walks the deny list");
        var lines = new List<string>();
        string? ssh = null, sshTarget = null, aws = null;
        await using var kit = await LaunchKit.StartAsync(log: l => { lock (lines) lines.Add(l); }, hostWith: (root, host) =>
        {
            var home = Path.Combine(root, "home");
            ssh = Path.Combine(home, ".ssh");
            sshTarget = Path.Combine(home, "dotfiles", "ssh");
            aws = Path.Combine(home, ".aws");
            return host with { Lstat = p => p == ssh ? PathEntry.LinkTo("dotfiles/ssh") : p == aws ? PathEntry.LinkTo(aws) : DeniedLinks.HostLstat(p) };
        });
        kit.Backend.Script = (_, p) => { p.Exit(0); return Task.CompletedTask; };
        await kit.Bus.PersonTellAsync("alpha", "dev1", "hello", ct: Ct);
        await kit.OutcomeAsync("dev1");

        string json;
        lock (kit.Backend.Requests) json = kit.Backend.Requests.Single().Json;
        var denied = JsonNode.Parse(json)!["filesystem"]!["deniedPaths"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        Assert.Contains(sshTarget!, denied);
        Assert.DoesNotContain(ssh!, denied);
        Assert.DoesNotContain(aws!, denied);
        lock (lines)
        {
            Assert.Contains(lines, l => l.Contains($"denied path {ssh} is a dangling link: {sshTarget} is denied in its place", StringComparison.Ordinal));
            Assert.Contains(lines, l => l.Contains($"denied path {aws} is a link loop", StringComparison.Ordinal) && l.EndsWith("it is left out of the request", StringComparison.Ordinal));
        }
    }
}
