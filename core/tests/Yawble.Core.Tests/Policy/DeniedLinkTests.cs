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

        /// <summary>
        /// The production canonicaliser on the fake disk (HostPathCanonicalizer's POSIX walk): a link in any component is
        /// followed and a ".." goes to the real parent of what is resolved so far; at the first missing name the rest is
        /// appended, a ".." in it collapsed by text and the result walked again. The path unchanged on a loop.
        /// </summary>
        public string Canonical(string path)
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
                    if (++hops > 40) return path;
                    if (t.StartsWith('/')) current = "/";
                    pending.InsertRange(0, t.Split('/', StringSplitOptions.RemoveEmptyEntries));
                    continue;
                }
                if (!present.Contains(next))
                {
                    List<string> tail = [part, .. pending];
                    if (!tail.Contains("..")) return next + string.Concat(pending.Select(s => "/" + s));
                    if (++hops > 40) return path;
                    var stack = current.Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
                    foreach (var s in tail)
                    {
                        if (s == "..") { if (stack.Count > 0) stack.RemoveAt(stack.Count - 1); }
                        else if (s != ".") stack.Add(s);
                    }
                    current = "/";
                    pending = stack;
                    continue;
                }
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
    public void ARewriteOntoTheRootTheHomeTheAppRootOrAGrantRefusesTheRun()
    {
        var paths = new PolicyPaths(TargetOs.Linux, "/home/alice");
        // A rewrite that would deny a grant (a missing grant folder): never dropped, never denied as the grant: refused.
        var disk = AliceHome().Link("/home/alice/.ssh", "/srv/grant");
        var e = Assert.Throws<DeniedPathRefusedException>(() =>
            DeniedLinks.Apply(["/home/alice/.ssh", "/home/alice/.aws/"], disk.Lstat, paths, ["/srv/grant", "/home/alice/.aws"]));
        Assert.Equal("denied path /home/alice/.ssh is a dangling link onto /srv/grant (the app root or a grant)", Assert.Single(e.Reasons).Split(':')[0]);
        // A kept path given as one of those places, no link on the way, is never touched by this rule.
        var (denied, changes) = DeniedLinks.Apply(["/home/alice/.aws/"], disk.Lstat, paths, ["/srv/grant", "/home/alice/.aws"]);
        Assert.Equal(["/home/alice/.aws/"], denied);
        Assert.Empty(changes);
    }

    // ---- a denied path a link turns into /, the home, the app root or a grant refuses the run

    private const string AliceRw = "/home/alice/src/proj";
    private const string AliceRo = "/home/alice/src/ref";
    private const string AliceApp = "/home/alice/.local/share/yawble";

    /// <summary>The fixture's policy with a read/write grant (~/src/proj), a read-only one (~/src/ref) and extra denials.</summary>
    private static GlobalPolicy WithGrants(params string[] denied) => PolicyFixtures.Global with
    {
        Filesystem = PolicyFixtures.Global.Filesystem with
        {
            Readwrite = ["~/src/proj"],
            Readonly = ["~/src/ref"],
            Denied = [.. PolicyFixtures.Global.Filesystem.Denied, .. denied],
        },
    };

    private static DeniedPathRefusedException Refused(TargetOs os, FakeDisk disk, GlobalPolicy global) =>
        Assert.Throws<DeniedPathRefusedException>(() => Compile(os, disk, global));

    /// <summary>The one reason for <paramref name="given"/>, up to its colon: "denied path X is a link to Y (what)".</summary>
    private static string Reason(DeniedPathRefusedException e, string given) =>
        Assert.Single(e.Reasons, r => r.StartsWith($"denied path {given} ", StringComparison.Ordinal)).Split(": ")[0];

    [Theory]
    // A valid link onto each place, its target written plainly, with a trailing slash, with // or /./, relative.
    [InlineData("/home/alice", "/home/alice", "the home")]
    [InlineData("/home/alice/", "/home/alice", "the home")]
    [InlineData("..", "/home", null)]
    [InlineData("../alice/.", "/home/alice", "the home")]
    [InlineData("//home//alice/./", "/home/alice", "the home")]
    [InlineData("/", "/", "the root")]
    [InlineData("../..", "/", "the root")]
    [InlineData("/./", "/", "the root")]
    [InlineData(AliceApp, AliceApp, "the app root")]
    [InlineData(".local/share/yawble/", AliceApp, "the app root")]
    [InlineData(".local//share/./yawble", AliceApp, "the app root")]
    [InlineData(AliceRw, AliceRw, "a read/write grant")]
    [InlineData("src/proj/", AliceRw, "a read/write grant")]
    [InlineData("/home/alice//src/./proj", AliceRw, "a read/write grant")]
    [InlineData(AliceRo, AliceRo, "a read-only grant")]
    [InlineData("./src/ref/", AliceRo, "a read-only grant")]
    public void AValidPolicyDenialLinkOntoTheHomeTheRootTheAppRootOrAGrantRefusesTheRun(string target, string place, string? what)
    {
        var disk = AliceHome().Folder(AliceRw).Folder(AliceRo).Folder(AliceApp).Link("/home/alice/.ssh", target);
        if (what is null)
        {
            // /home is none of them: kept as given (deny ~/.ssh; the OS resolves it to /home).
            Assert.Contains("/home/alice/.ssh", Denied(Compile(TargetOs.Linux, disk, WithGrants())));
            return;
        }
        var e = Refused(TargetOs.Linux, disk, WithGrants());
        Assert.Equal($"denied path /home/alice/.ssh is a link to {place} ({what})", Reason(e, "/home/alice/.ssh"));
        Assert.Contains("mend or remove the link, or take /home/alice/.ssh out of the deny list", e.Message);
        // Given with a trailing slash: the same.
        var paths = new PolicyPaths(TargetOs.Linux, "/home/alice");
        var slashed = Assert.Throws<DeniedPathRefusedException>(() => DeniedLinks.Apply(["/home/alice/.ssh/"], disk.Lstat, paths,
            [(AliceApp, "the app root"), (AliceRw, "a read/write grant"), (AliceRo, "a read-only grant")]));
        Assert.Equal($"denied path /home/alice/.ssh/ is a link to {place} ({what})", Reason(slashed, "/home/alice/.ssh/"));
    }

    [Theory]
    // A dangling link whose would-be target is a (missing) grant, written in each form, with and without a trailing slash.
    [InlineData("src/proj", AliceRw, "a read/write grant")]
    [InlineData("src/proj/", AliceRw, "a read/write grant")]
    [InlineData("/home/alice//src/./proj", AliceRw, "a read/write grant")]
    [InlineData("//home/alice/src/proj/", AliceRw, "a read/write grant")]
    [InlineData("src/ref", AliceRo, "a read-only grant")]
    [InlineData("./src/./ref//", AliceRo, "a read-only grant")]
    public void ADanglingPolicyDenialOntoAGrantRefusesTheRun(string target, string place, string what)
    {
        var disk = AliceHome().Folder("/home/alice/src").Link("/home/alice/.ssh", target);
        var e = Refused(TargetOs.Linux, disk, WithGrants());
        Assert.Equal($"denied path /home/alice/.ssh is a dangling link onto {place} ({what})", Reason(e, "/home/alice/.ssh"));
        var slashed = Assert.Throws<DeniedPathRefusedException>(() => DeniedLinks.Apply(["/home/alice/.ssh/"], disk.Lstat,
            new PolicyPaths(TargetOs.Linux, "/home/alice"), [place]));
        Assert.Contains("/home/alice/.ssh/ is a dangling link onto " + place, Assert.Single(slashed.Reasons));
    }

    [Theory]
    [InlineData("/home/alice", "the home")]
    [InlineData("/home/alice/", "the home")]
    [InlineData("//home/./alice", "the home")]
    [InlineData(AliceApp, "the app root")]
    [InlineData("/home/alice/.local/share//yawble/", "the app root")]
    public void ADanglingLinkOntoAMissingHomeOrAppRootRefusesTheRun(string target, string what)
    {
        // A dangling link onto the home or the app root needs that place missing: here only /srv and /home exist.
        var disk = new FakeDisk().Folder("/srv").Folder("/home").Link("/srv/keys", target);
        var e = Refused(TargetOs.Linux, disk, WithGrants("/srv/keys"));
        Assert.Equal($"denied path /srv/keys is a dangling link onto {(what == "the home" ? "/home/alice" : AliceApp)} ({what})", Reason(e, "/srv/keys"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ThroughASecondLinkRefusesTheRun(bool valid)
    {
        var disk = AliceHome().Folder("/home/alice/src").Link("/home/alice/.ssh", "dotfiles/ssh").Link("/home/alice/dotfiles/ssh", "../src/proj/");
        if (valid) disk.Folder(AliceRw);
        var e = Refused(TargetOs.Linux, disk, WithGrants());
        Assert.Equal($"denied path /home/alice/.ssh is {(valid ? "a link to" : "a dangling link onto")} {AliceRw} (a read/write grant)", Reason(e, "/home/alice/.ssh"));
    }

    [Theory]
    [InlineData(true, "/home/alice/dot/proj")]
    [InlineData(false, "/home/alice/dot/proj")]
    [InlineData(true, "/home/alice/dot/./proj/")]
    [InlineData(false, "/home/alice/dot//proj/")]
    public void ViaALinkedParentRefusesTheRun(bool valid, string given)
    {
        // ~/dot -> src: ~/dot/proj is the grant ~/src/proj, real or still missing.
        var disk = AliceHome().Folder("/home/alice/src").Link("/home/alice/dot", "src");
        if (valid) disk.Folder(AliceRw);
        // The merger normalises the policy's spelling (//, /., a trailing slash) before the walk sees it.
        var e = Refused(TargetOs.Linux, disk, WithGrants(given));
        Assert.Equal($"denied path /home/alice/dot/proj is a link to {AliceRw} (a read/write grant)", Reason(e, "/home/alice/dot/proj"));
        // Given to the walk as written: the same place.
        var direct = Assert.Throws<DeniedPathRefusedException>(() => DeniedLinks.Apply([given], disk.Lstat,
            new PolicyPaths(TargetOs.Linux, "/home/alice"), [AliceRw]));
        Assert.Contains($" {AliceRw} (", Assert.Single(direct.Reasons));
    }

    [Theory]
    [InlineData("/USERS/alice/SRC/proj", true)]
    [InlineData("/users/ALICE/src/PROJ/", false)]
    [InlineData("/Users/Alice", true)]
    public void OnMacOSADifferentCaseIsTheSamePlace(string target, bool implicitSsh)
    {
        // The fake disk is case-sensitive, so the link dangles: its would-be target is the grant (or the home) in another case.
        var disk = new FakeDisk().Folder("/Users/alice/Library").Folder("/Users/alice/src");
        var global = PolicyFixtures.Global with { Filesystem = PolicyFixtures.Global.Filesystem with { Readwrite = ["~/src/proj"] } };
        var given = implicitSsh ? "/Users/alice/.ssh" : "/Users/alice/.claude";
        disk.Link(given, target);
        var e = Assert.Throws<DeniedPathRefusedException>(() => Compile(TargetOs.MacOS, disk, global));
        Assert.Equal($"denied path {given} is a dangling link onto {target.TrimEnd('/')} ({(target == "/Users/Alice" ? "the home" : "a read/write grant")})", Reason(e, given));
    }

    [Theory]
    [InlineData(TargetOs.Linux, "/home/alice", "/.claude", false)]
    [InlineData(TargetOs.Linux, "/home/alice", "/.claude", true)]
    [InlineData(TargetOs.Linux, "/home/alice", "/.claude.json", true)]
    [InlineData(TargetOs.MacOS, "/Users/alice", "/.claude", false)]
    [InlineData(TargetOs.MacOS, "/Users/alice", "/.claude", true)]
    [InlineData(TargetOs.MacOS, "/Users/alice", "/.ssh", false)]
    [InlineData(TargetOs.MacOS, "/Users/alice", "/.ssh", true)]
    [InlineData(TargetOs.MacOS, "/Users/alice", "/Library/Keychains", false)]
    public void EachImplicitDenialOntoAGrantRefusesTheRun(TargetOs os, string home, string name, bool valid)
    {
        // Before this rule an implicit denial dangling onto a grant was left out and the run started with the grant open.
        var disk = new FakeDisk().Folder(home + "/Library").Folder(home + "/src").Link(home + name, home + "/src/new/");
        if (valid) disk.Folder(home + "/src/new");
        var global = PolicyFixtures.Global with { Filesystem = PolicyFixtures.Global.Filesystem with { Readwrite = ["~/src/new"] } };
        var e = Assert.Throws<DeniedPathRefusedException>(() => Compile(os, disk, global));
        Assert.Equal($"denied path {home + name} is {(valid ? "a link to" : "a dangling link onto")} {home}/src/new (a read/write grant)", Reason(e, home + name));
        // As given with a trailing slash (~/.claude/): the same.
        var slashed = Assert.Throws<DeniedPathRefusedException>(() => DeniedLinks.Apply([home + name + "/"], disk.Lstat,
            new PolicyPaths(os, home), [home + "/src/new"]));
        Assert.Contains($"denied path {home + name}/ is", Assert.Single(slashed.Reasons));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheAppsCredentialFolderOntoAGrantRefusesTheRun(bool valid)
    {
        var credentials = PolicyFixtures.Run(TargetOs.Linux, CredentialMode.ClaudeSubscription).Layout.CredentialDir;
        var disk = AliceHome().Folder("/home/alice/src").Link(credentials, "/home/alice/src/proj");
        if (valid) disk.Folder(AliceRw);
        var e = Refused(TargetOs.Linux, disk, WithGrants());
        Assert.Equal($"denied path {credentials} is {(valid ? "a link to" : "a dangling link onto")} {AliceRw} (a read/write grant)", Reason(e, credentials));
    }

    [Fact]
    public void ALinkOntoAPathInsideAGrantIsStillDeniedAtItsTarget()
    {
        var dangling = AliceHome().Folder(AliceRw).Link("/home/alice/.ssh", "src/proj/keys");
        var compiled = Compile(TargetOs.Linux, dangling, WithGrants());
        Assert.Contains(AliceRw + "/keys", Denied(compiled));
        Assert.Contains(AliceRw, compiled.Request["filesystem"]!["readwritePaths"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Empty(SandboxRequestInvariants.Check(compiled, PolicyFixtures.Run(TargetOs.Linux, CredentialMode.ClaudeSubscription)));
        // A valid one: kept as given (the OS resolves it to the folder inside the grant).
        var valid = AliceHome().Folder(AliceRw + "/keys").Link("/home/alice/.ssh", "src/proj/keys");
        Assert.Contains("/home/alice/.ssh", Denied(Compile(TargetOs.Linux, valid, WithGrants())));
        // A loop is still left out, a missing name followed by .. too.
        var loop = AliceHome().Link("/home/alice/.ssh", ".ssh");
        Assert.Null(Assert.Single(Compile(TargetOs.Linux, loop, WithGrants()).DeniedChanges).Emitted);
        var dotdot = AliceHome().Folder(AliceRw).Link("/home/alice/.ssh", "gone/../src/proj");
        Assert.StartsWith("a missing folder followed by ..", Assert.Single(Compile(TargetOs.Linux, dotdot, WithGrants()).DeniedChanges).Why);
    }

    [Theory]
    [InlineData("/home/alice", "the home")]
    [InlineData("/", "the root")]
    [InlineData(AliceApp, "the app root")]
    [InlineData(AliceRw, "a grant")]
    [InlineData(AliceRo, "a grant")]
    public void ThroughTheProductionCanonicaliserAValidLinkRefusesTheRun(string target, string what)
    {
        // Production resolves every path before the walk: the merger, which still has each denial as given, refuses it.
        var disk = AliceHome().Folder(AliceRw).Folder(AliceRo).Folder(AliceApp).Link("/home/alice/.ssh", target);
        string Canon(string p) => disk.Real(p) ?? p;
        var run = PolicyFixtures.Run(TargetOs.Linux, CredentialMode.ClaudeSubscription) with { DeniedLstat = disk.Lstat };
        var e = Assert.Throws<PolicyException>(() => SandboxRequestCompiler.Compile(WithGrants(), null, null, run, Canon));
        Assert.Contains(e.Errors, r => r.StartsWith($"filesystem: the denied '/home/alice/.ssh' is a link to '{target}' ({what})", StringComparison.Ordinal));
        // An implicit denial (~/.claude) the same; and without the walk (no lstat) too.
        var claude = AliceHome().Folder(AliceRw).Link("/home/alice/.claude", "src/proj");
        string ClaudeCanon(string p) => claude.Real(p) ?? p;
        var e2 = Assert.Throws<PolicyException>(() => SandboxRequestCompiler.Compile(WithGrants(), null, null,
            PolicyFixtures.Run(TargetOs.Linux, CredentialMode.ClaudeSubscription), ClaudeCanon));
        Assert.Contains(e2.Errors, r => r.StartsWith($"filesystem: the denied '/home/alice/.claude' is a link to '{AliceRw}' (a grant)", StringComparison.Ordinal));
    }

    [Fact]
    public void ADenialGivenAsTheGrantItselfStillDropsTheGrant()
    {
        // No link on the denial (even with a linked parent shared by the grant): the old rule, deny wins, the grant goes.
        var disk = AliceHome().Folder("/data/src/proj").Link("/home/alice/src", "/data/src");
        string Canon(string p) => disk.Real(p) ?? p;
        var run = PolicyFixtures.Run(TargetOs.Linux, CredentialMode.ClaudeSubscription) with { DeniedLstat = disk.Lstat };
        var compiled = SandboxRequestCompiler.Compile(WithGrants("~/src/proj"), null, null, run, Canon);
        Assert.Contains("/data/src/proj", Denied(compiled));
        Assert.DoesNotContain("/data/src/proj", compiled.Request["filesystem"]!["readwritePaths"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    // ---- card 1002: a ".." after a link in a policy path is resolved where the OS resolves it (realpath(3))

    /// <summary>~/l -> ~/src/x (absolute), with the grants ~/src/proj (rw) and ~/src/ref (ro) and the app root present.</summary>
    private static FakeDisk DotDotHome() =>
        AliceHome().Folder(AliceRw).Folder(AliceRo).Folder(AliceApp).Folder("/home/alice/src/x").Link("/home/alice/l", "/home/alice/src/x");

    /// <summary>The production pipeline on the fake disk: its canonicaliser (as HostPathCanonicalizer), the walk, the invariants.</summary>
    private static (string? Refused, CompiledRun? Run) Production(TargetOs os, FakeDisk disk, GlobalPolicy global)
    {
        var run = PolicyFixtures.Run(os, CredentialMode.ClaudeSubscription) with { DeniedLstat = disk.Lstat };
        try
        {
            var c = SandboxRequestCompiler.Compile(global, null, null, run, disk.Canonical);
            var problems = SandboxRequestInvariants.Check(c, run, disk.Canonical);
            return problems.Count > 0 ? ("invariants: " + string.Join(" | ", problems), null) : (null, c);
        }
        catch (PolicyException e) { return (string.Join(" | ", e.Errors), null); }
    }

    private static List<string> Granted(CompiledRun c, string key) =>
        c.Request["filesystem"]![key]!.AsArray().Select(n => n!.GetValue<string>()).ToList();

    private static void AssertRefusedAsALink(TargetOs os, FakeDisk disk, GlobalPolicy global, string written, string place, string what)
    {
        var (refused, _) = Production(os, disk, global);
        Assert.NotNull(refused);
        Assert.Contains($"filesystem: the denied '{written}' is a link to '{place}' ({what})", refused);
        Assert.Contains($"take '{written}' out of the deny list", refused);
    }

    [Theory]
    [InlineData("~/l/../proj", "/home/alice/l/../proj", AliceRw)]               // onto the read/write grant
    [InlineData("~/l/../ref", "/home/alice/l/../ref", AliceRo)]                 // onto the read-only grant
    [InlineData("~/l/../proj/", "/home/alice/l/../proj", AliceRw)]              // a trailing slash
    [InlineData("~/l//..//proj", "/home/alice/l/../proj", AliceRw)]             // //
    [InlineData("~/l/./.././proj", "/home/alice/l/../proj", AliceRw)]           // /./
    [InlineData("/home/alice/l/../proj", "/home/alice/l/../proj", AliceRw)]     // written in full
    public void ADotDotAfterALinkInAPolicyDenialOntoAGrant_RefusesTheRun(string denial, string written, string place)
    {
        // l -> ~/src/x: to the OS ~/l/../proj is ~/src/proj (the grant), never ~/proj as the text says.
        AssertRefusedAsALink(TargetOs.Linux, DotDotHome(), WithGrants(denial), written, place, "a grant");
        // The read-only grant ~/proj the text names changes nothing: the denial is still the grant it reaches.
        var global = WithGrants(denial) with { Filesystem = WithGrants(denial).Filesystem with { Readonly = ["~/src/ref", "~/proj"] } };
        AssertRefusedAsALink(TargetOs.Linux, DotDotHome().Folder("/home/alice/proj"), global, written, place, "a grant");
    }

    [Theory]
    [InlineData("~/l/../..", "/home/alice/l/../..", "/home/alice", "the home")]
    [InlineData("~/l/../../", "/home/alice/l/../..", "/home/alice", "the home")]
    [InlineData("~/l/../../.local/share/yawble", "/home/alice/l/../../.local/share/yawble", AliceApp, "the app root")]
    [InlineData("~/dotfiles/r/../../..", "/home/alice/dotfiles/r/../../..", "/", "the root")]      // by text /home
    [InlineData("~/dotfiles/r//../.././../", "/home/alice/dotfiles/r/../../..", "/", "the root")]
    public void ADotDotAfterALinkInAPolicyDenialOntoTheHomeTheAppRootOrTheRoot_RefusesTheRun(string denial, string written, string place, string what)
    {
        var disk = DotDotHome().Folder("/srv/a/b").Link("/home/alice/dotfiles/r", "/srv/a/b");
        AssertRefusedAsALink(TargetOs.Linux, disk, WithGrants(denial), written, place, what);
    }

    [Fact]
    public void TwoLinksEachFollowedByDotDot_RefusesTheRun()
    {
        // ~/a -> src/x (relative), ~/src/b -> ~/src/y: ~/a/.. is ~/src, ~/src/b/.. is ~/src again, then proj.
        var disk = DotDotHome().Folder("/home/alice/src/y").Link("/home/alice/a", "src/x").Link("/home/alice/src/b", "/home/alice/src/y");
        AssertRefusedAsALink(TargetOs.Linux, disk, WithGrants("~/a/../b/../proj"), "/home/alice/a/../b/../proj", AliceRw, "a grant");
    }

    [Fact]
    public void ADotDotAfterALinkUnderALinkedParent_RefusesTheRun()
    {
        // ~/p -> dotfiles, ~/dotfiles/l -> ../src/x: ~/p/l/.. is ~/src.
        var disk = DotDotHome().Link("/home/alice/p", "dotfiles").Link("/home/alice/dotfiles/l", "../src/x");
        AssertRefusedAsALink(TargetOs.Linux, disk, WithGrants("~/p/l/../proj"), "/home/alice/p/l/../proj", AliceRw, "a grant");
    }

    [Theory]
    [InlineData("~/l/../Proj/", "/Users/alice/l/../Proj", "/Users/alice/src/Proj")]
    [InlineData("~/l/../PROJ", "/Users/alice/l/../PROJ", "/Users/alice/src/PROJ")]
    public void OnMacOS_ADotDotAfterALinkOntoAGrantInAnotherCase_RefusesTheRun(string denial, string written, string place)
    {
        // The fake disk is case-sensitive: the name is missing, so the canonicaliser keeps it as written under the real ~/src.
        var disk = new FakeDisk().Folder("/Users/alice/Library").Folder("/Users/alice/src/proj").Folder("/Users/alice/src/x")
            .Link("/Users/alice/l", "/Users/alice/src/x");
        var global = PolicyFixtures.Global with
        {
            Filesystem = PolicyFixtures.Global.Filesystem with { Readwrite = ["~/src/proj"], Denied = [.. PolicyFixtures.Global.Filesystem.Denied, denial] },
        };
        AssertRefusedAsALink(TargetOs.MacOS, disk, global, written, place, "a grant");
    }

    [Fact]
    public void AGrantWrittenWithADotDotAfterALink_IsGrantedAtItsRealPlace()
    {
        var global = PolicyFixtures.Global with
        {
            Filesystem = PolicyFixtures.Global.Filesystem with { Readwrite = ["~/l/../proj"], Readonly = ["~/l/../ref/"] },
        };
        var (refused, c) = Production(TargetOs.Linux, DotDotHome(), global);
        Assert.Null(refused);
        Assert.Contains(AliceRw, Granted(c!, "readwritePaths"));
        Assert.DoesNotContain("/home/alice/proj", Granted(c!, "readwritePaths"));
        Assert.Contains(AliceRo, Granted(c!, "readonlyPaths"));
        Assert.DoesNotContain("/home/alice/ref", Granted(c!, "readonlyPaths"));
        // A denial written the same way as the grant: the place itself as given, the old rule (deny wins, the grant goes).
        var same = global with { Filesystem = global.Filesystem with { Denied = [.. global.Filesystem.Denied, "~/l/../proj"] } };
        var (refused2, c2) = Production(TargetOs.Linux, DotDotHome(), same);
        Assert.Null(refused2);
        Assert.Contains(AliceRw, Denied(c2!));
        Assert.DoesNotContain(AliceRw, Granted(c2!, "readwritePaths"));
    }

    [Fact]
    public void ADotDotAfterALinkWithNoGrantThere_IsDeniedAtTheRealPlace()
    {
        var disk = DotDotHome().Folder("/home/alice/src/secret");
        var (refused, c) = Production(TargetOs.Linux, disk, WithGrants("~/l/../secret"));
        Assert.Null(refused);
        Assert.Contains("/home/alice/src/secret", Denied(c!));
        Assert.DoesNotContain("/home/alice/secret", Denied(c!));
    }

    [Theory]
    [InlineData("~/src/../src/proj")]
    [InlineData("~/dotfiles/../src/proj/")]
    public void ADotDotAfterARealFolder_IsUnchanged_DenyWinsAndTheGrantGoes(string denial)
    {
        // No link on the way: the text and the disk agree, the old rule.
        var (refused, c) = Production(TargetOs.Linux, DotDotHome(), WithGrants(denial));
        Assert.Null(refused);
        Assert.Contains(AliceRw, Denied(c!));
        Assert.DoesNotContain(AliceRw, Granted(c!, "readwritePaths"));
        var (_, c2) = Production(TargetOs.Linux, DotDotHome(), WithGrants("~/dotfiles/../secret"));
        Assert.Contains("/home/alice/secret", Denied(c2!));
    }

    [Theory]
    [InlineData("~/gone/../secret", "/home/alice/secret")]
    [InlineData("~/l/gone/../secret", "/home/alice/src/x/secret")]  // the link first, then the missing name: text after it
    public void AMissingNameThenDotDot_IsUnchanged_CollapsedByText(string denial, string place)
    {
        var (refused, c) = Production(TargetOs.Linux, DotDotHome(), WithGrants(denial));
        Assert.Null(refused);
        Assert.Contains(place, Denied(c!));
        // Onto a grant through a missing name: no link met, the old rule (deny wins).
        var (refused2, c2) = Production(TargetOs.Linux, DotDotHome(), WithGrants("~/gone/../src/proj"));
        Assert.Null(refused2);
        Assert.Contains(AliceRw, Denied(c2!));
        Assert.DoesNotContain(AliceRw, Granted(c2!, "readwritePaths"));
    }

    [Fact]
    public void Resolve_HandsDotDotToTheCanonicaliserOnLinuxAndMacOS_AndCollapsesItFirstOnWindows()
    {
        var seen = new List<string>();
        string Spy(string p) { seen.Add(p); return p; }
        Assert.Equal("/home/alice/proj", new PolicyPaths(TargetOs.Linux, "/home/alice", Spy).Resolve("~/l/./..//proj/"));
        Assert.Equal("/Users/alice/proj", new PolicyPaths(TargetOs.MacOS, "/Users/alice", Spy).Resolve("~/l/../proj"));
        Assert.Equal(@"C:\Users\alice\proj", new PolicyPaths(TargetOs.Windows, @"C:\Users\alice", Spy).Resolve(@"~\l\..\proj"));
        Assert.Equal(["/home/alice/l/../proj", "/Users/alice/l/../proj", @"C:\Users\alice\proj"], seen);
        // With no canonicaliser (golden tests) the text collapse is as before: above the root is still unusable.
        var plain = new PolicyPaths(TargetOs.Linux, "/home/alice");
        Assert.Equal("/home/alice/proj", plain.Resolve("~/l/../proj"));
        Assert.Null(plain.Resolve("/home/../../x"));
        Assert.Null(plain.Resolve("relative/../x"));
        Assert.Equal("/", plain.Expand("//./"));
        Assert.Equal("/home/alice/l/../..", plain.Expand("~/l/../../"));
    }

    [Fact]
    public void OnTheRealDisk_ADotDotAfterALinkIsResolvedPhysically()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows resolves .. by text: the POSIX walk runs only on Linux and macOS hosts");
        var dir = HostPathCanonicalizer.Canonicalize(Directory.CreateDirectory(Path.Combine(TestTemp.Root, "yawble-1002-" + Guid.NewGuid().ToString("N")[..8])).FullName);
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "src", "x"));
            Directory.CreateDirectory(Path.Combine(dir, "src", "proj"));
            Directory.CreateSymbolicLink(Path.Combine(dir, "l"), Path.Combine(dir, "src", "x"));
            var paths = new PolicyPaths(TargetOsExtensions.Host, dir, HostPathCanonicalizer.Canonicalize);
            Assert.Equal(dir + "/src/proj", paths.Resolve(dir + "/l/../proj"));
            Assert.Equal(dir + "/src/proj", paths.Resolve(dir + "/l/../proj/"));
            Assert.Equal(dir + "/src/new", paths.Resolve(dir + "/l/../new"));         // a missing tail under the real parent
            Assert.Equal(dir + "/secret", paths.Resolve(dir + "/gone/../secret"));    // a missing name then ..: by text
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void WindowsIsNeverWalkedNorRefusedForALink()
    {
        var run = PolicyFixtures.Run(TargetOs.Windows, CredentialMode.ClaudeSubscription);
        var plain = SandboxRequestCompiler.Compile(PolicyFixtures.Global, null, null, run);
        // Every path a link to the home, as the walk and the canonicaliser would see it: Windows is unchanged.
        var walked = SandboxRequestCompiler.Compile(PolicyFixtures.Global, null, null, run with { DeniedLstat = _ => PathEntry.LinkTo(@"C:\Users\alice") });
        Assert.Equal(plain.RequestJson, walked.RequestJson);
        Assert.DoesNotContain(PolicyMerger.Merge(PolicyFixtures.Global, null, null, run.Layout,
            p => p.EndsWith(@"\.ssh", StringComparison.OrdinalIgnoreCase) ? @"C:\Users\alice" : p).Violations,
            v => v.Contains("is a link to"));
    }

    [Fact]
    public void TheInvariantsRefuseADeniedPathThatIsTheRootTheHomeTheAppRootOrAGrant()
    {
        var run = PolicyFixtures.Run(TargetOs.Linux, CredentialMode.ClaudeSubscription);
        var compiled = SandboxRequestCompiler.Compile(WithGrants(), null, null, run);
        Assert.Empty(SandboxRequestInvariants.Check(compiled, run));
        foreach (var forged in new[] { "/", "/home/alice", "/home/alice/", AliceApp, AliceRw + "/", AliceRo })
        {
            var request = (JsonObject)compiled.Request.DeepClone();
            request["filesystem"]!["deniedPaths"]!.AsArray().Add(forged);
            Assert.Contains(SandboxRequestInvariants.CheckRequest(request, run), p => p == $"filesystem.deniedPaths: '{forged}' is never denied (the root, the home, the app root or a grant)");
        }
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
