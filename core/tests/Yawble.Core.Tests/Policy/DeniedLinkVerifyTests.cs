using System.Text.Json.Nodes;
using Yawble.Core.Agents;
using Yawble.Core.Integrations;
using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Storage;
using Yawble.Core.Tests.Launch;
using Xunit;

namespace Yawble.Core.Tests.Policy;

/// <summary>
/// Verify of the walk of the Linux and macOS deny list (<see cref="DeniedLinks"/>) against bypass inputs. The disk is a fake that answers lstat(2) like the OS (every component but the last followed) over a
/// realpath(3)-like walk: a link in ANY component is followed, relative targets, "." and ".." are resolved, more than 40
/// links is a loop. <see cref="Disk.Refused"/> stands in for sandbox 1.1.0: it refuses a denied path that is, or runs
/// through, a dangling link or a loop. The security rule checked throughout: nothing denied loses its denial because of a
/// rewrite unless it is a loop. Tests named Finding_ pin what the code does today where it departs from the card.
/// </summary>
public sealed class DeniedLinkVerifyTests
{
    [Theory]
    [InlineData("../src/proj")]
    [InlineData("..//src/./proj/")]
    [InlineData("../../alice/src/proj")]
    [InlineData("../src")]
    [InlineData("../src/proj/private")]
    public void Card1038_ChainedDanglingLinkProtectsTeamGrantsAndAllowsSibling(string tail)
    {
        var disk = Linux().Link(Home + "/probe", "second").Link(Home + "/second", "missing/leaf");
        var written = Home + "/probe/" + tail;
        var paths = new PolicyPaths(TargetOs.Linux, Home);
        foreach (var write in new[] { false, true })
        {
            var layout = PolicyFixtures.Layout(TargetOs.Linux, AgentCli.Claude);
            var merged = PolicyMerger.Merge(Policy([written]), null, null, layout, disk.Canonical,
                teamFolders: [new TeamFolderGrant(Grant, write)], deniedLstat: disk.Lstat);
            Assert.Contains(merged.Violations, v => v.Contains("dangling link and then '..'"));
            var e = Assert.Throws<DeniedPathRefusedException>(() => DeniedLinks.Apply([written], disk.Lstat,
                paths, [(Grant, write ? "a read/write grant" : "a read-only grant")]));
            Assert.Contains(written, e.Message);
            Assert.Contains(disk.Canonical(written), e.Message);
            Assert.Contains(Grant, e.Message);

            var allowed = Home + "/probe/../src/sibling";
            var control = PolicyMerger.Merge(Policy([allowed]), null, null, layout, disk.Canonical,
                teamFolders: [new TeamFolderGrant(Grant, write)], deniedLstat: disk.Lstat);
            Assert.Empty(control.Violations);
            Assert.Contains(Grant, write ? control.Policy.Readwrite : control.Policy.Readonly);
            var applied = DeniedLinks.Apply([allowed], disk.Lstat, paths, [(Grant, "grant")]);
            Assert.Empty(applied.Denied);
            var started = Production(Policy([allowed], write ? [Grant] : null, write ? null : [Grant]), disk);
            Assert.False(started.Refused, started.Why);
            Assert.Contains(disk.Canonical(allowed), started.Denied);
            Assert.Contains(Grant, write ? started.Rw : started.Ro);
        }
    }

    [Fact]
    public void Card1038_DotDotOnlyInsideLinkTargetDoesNotActivateWrittenDotDotRule()
    {
        var disk = Linux().Link(Home + "/probe", "absent/../secret");
        var written = Home + "/probe";
        Assert.Null(DeniedLinks.DanglingThenDotDot(written, disk.Lstat));
        var applied = DeniedLinks.Apply([written], disk.Lstat, new PolicyPaths(TargetOs.Linux, Home), [(Grant, "grant")]);
        Assert.Empty(applied.Denied);
        Assert.Contains("a missing folder followed by ..", Assert.Single(applied.Changes).Why);
        var merged = PolicyMerger.Merge(Policy([written], [Grant]), null, null,
            PolicyFixtures.Layout(TargetOs.Linux, AgentCli.Claude), disk.Canonical, deniedLstat: disk.Lstat);
        Assert.Empty(merged.Violations);
        var started = Production(Policy([written], [Grant]), disk);
        Assert.False(started.Refused, started.Why);
        Assert.Contains(Home + "/secret", started.Denied);
        Assert.Contains(Grant, started.Rw);
    }

    private const string Home = "/home/alice";
    private const string App = Home + "/.local/share/yawble";
    private const string Ssh = Home + "/.ssh";
    private const string MacHome = "/Users/alice";
    private const string Keychains = MacHome + "/Library/Keychains";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Disk
    {
        public Dictionary<string, string> Links { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Present { get; } = new(StringComparer.Ordinal) { "/" };
        /// <summary>Folders whose entries cannot be looked at (no search permission): lstat of anything below is EACCES.</summary>
        public HashSet<string> Unreadable { get; } = new(StringComparer.Ordinal);
        public List<string> Asked { get; } = [];

        public Disk Link(string path, string target) { Links[path] = target; return this; }
        public Disk Folder(string path) { Present.Add(path); return this; }

        private static string[] Split(string p) => p.Split('/', StringSplitOptions.RemoveEmptyEntries);
        private static string Join(IEnumerable<string> parts) => "/" + string.Join('/', parts);

        private bool Exists(string p) => p == "/" || Present.Contains(p)
            || Present.Concat(Links.Keys).Any(x => x.StartsWith(p + "/", StringComparison.Ordinal));
        private bool Blocked(string p) => Unreadable.Any(u => p.StartsWith(u + "/", StringComparison.Ordinal));

        public enum Outcome { Ok, Missing, Loop, Denied }

        /// <summary>realpath(3): the real path, or why there is none.</summary>
        public (string? Real, Outcome Outcome) Walk(string path)
        {
            if (!path.StartsWith('/')) return (null, Outcome.Missing);
            var parts = new LinkedList<string>(Split(path));
            var done = new List<string>();
            var hops = 0;
            while (parts.Count > 0)
            {
                var part = parts.First!.Value;
                parts.RemoveFirst();
                if (part == ".") continue;
                if (part == "..") { if (done.Count > 0) done.RemoveAt(done.Count - 1); continue; }
                var next = Join(done.Append(part));
                if (Blocked(next)) return (null, Outcome.Denied);
                if (Links.TryGetValue(next, out var target))
                {
                    if (++hops > 40) return (null, Outcome.Loop);
                    if (target.StartsWith('/')) done.Clear();
                    foreach (var t in Split(target).Reverse()) parts.AddFirst(t);
                    continue;
                }
                if (!Exists(next)) return (null, Outcome.Missing);
                done.Add(part);
            }
            return (Join(done), Outcome.Ok);
        }

        public string? RealPath(string path) => Walk(path).Real;

        /// <summary>
        /// HostPathCanonicalizer's POSIX walk on this disk: a link in any component followed, ".." to the real
        /// parent of what is resolved so far (staying at /); at the first missing name the rest is appended, a ".." in it
        /// collapsed by text and the result walked again. The path unchanged on a loop.
        /// </summary>
        public string Canonical(string path)
        {
            var current = "/";
            var pending = Split(path).ToList();
            var hops = 0;
            while (pending.Count > 0)
            {
                var part = pending[0];
                pending.RemoveAt(0);
                if (part == ".") continue;
                if (part == "..") { var cut = current.LastIndexOf('/'); current = cut <= 0 ? "/" : current[..cut]; continue; }
                var next = (current == "/" ? "" : current) + "/" + part;
                if (Links.TryGetValue(next, out var t))
                {
                    if (++hops > 40) return path;
                    if (t.StartsWith('/')) current = "/";
                    pending.InsertRange(0, Split(t));
                    continue;
                }
                if (!Exists(next))
                {
                    List<string> tail = [part, .. pending];
                    if (!tail.Contains("..")) return next + string.Concat(pending.Select(s => "/" + s));
                    if (++hops > 40) return path;
                    var stack = Split(current).ToList();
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

        /// <summary>lstat(2): the parent is followed (any link in it), the last component is not.</summary>
        private PathEntry Entry(string path)
        {
            if (!path.StartsWith('/')) return PathEntry.Missing;
            var parts = Split(path);
            if (parts.Length == 0) return PathEntry.Present;
            var last = parts[^1];
            if (last is "." or "..")
                return Walk(path) switch
                {
                    (_, Outcome.Ok) => PathEntry.Present,
                    (_, Outcome.Missing) => PathEntry.Missing,
                    _ => PathEntry.Unreadable,
                };
            var (parent, outcome) = Walk(Join(parts[..^1]));
            if (outcome is Outcome.Loop or Outcome.Denied) return PathEntry.Unreadable;
            if (outcome is Outcome.Missing) return PathEntry.Missing;
            var key = parent == "/" ? "/" + last : parent + "/" + last;
            if (Blocked(key)) return PathEntry.Unreadable;
            if (Links.TryGetValue(key, out var t)) return PathEntry.LinkTo(t);
            return Exists(key) ? PathEntry.Present : PathEntry.Missing;
        }

        /// <summary>The seam handed to the code: every look is recorded.</summary>
        public PathEntry Lstat(string path)
        {
            lock (Asked) Asked.Add(path);
            return Entry(path);
        }

        /// <summary>Sandbox 1.1.0 stand-in: the denied paths it refuses (a dangling link or a loop anywhere on the path).</summary>
        public List<string> Refused(IEnumerable<string> denied) => denied.Where(d =>
        {
            var parts = Split(d);
            for (var i = 1; i <= parts.Length; i++)
            {
                var prefix = Join(parts[..i]);
                if (Entry(prefix).Kind == PathEntryKind.Link && Walk(prefix).Outcome is Outcome.Missing or Outcome.Loop) return true;
            }
            return false;
        }).ToList();
    }

    /// <summary>The fixture machine as it is: the home, the app root, ~/src and a project in it.</summary>
    private static Disk Linux() => new Disk().Folder(Home).Folder(App).Folder(Home + "/src/proj");
    private static Disk Mac() => new Disk().Folder(MacHome).Folder(MacHome + "/Library").Folder(MacHome + "/src");

    private static RunSpec Run(TargetOs os, Disk? disk) =>
        PolicyFixtures.Run(os, CredentialMode.ClaudeSubscription) with { DeniedLstat = disk is null ? null : disk.Lstat };

    private static CompiledRun Compile(TargetOs os, Disk? disk, GlobalPolicy? global = null) =>
        SandboxRequestCompiler.Compile(global ?? PolicyFixtures.Global, null, null, Run(os, disk));

    private static List<string> List(CompiledRun c, string key) =>
        c.Request["filesystem"]![key]!.AsArray().Select(n => n!.GetValue<string>()).ToList();

    private static List<string> Denied(CompiledRun c) => List(c, "deniedPaths");

    /// <summary>The deny list with nothing on the disk: every path kept as given (the list as compiled without the walk).</summary>
    private static List<string> Baseline(TargetOs os, GlobalPolicy? global = null) => Denied(Compile(os, null, global));

    private static GlobalPolicy WithGrant(string rw) => PolicyFixtures.Global with
    {
        Filesystem = PolicyFixtures.Global.Filesystem with { Readwrite = [rw] },
    };

    // ---- relative targets with . and ..

    [Theory]
    [InlineData("../alice/./gone", Home + "/gone")]
    [InlineData("./sub/../gone", Home + "/gone")]             // sub is real: its .. is taken on the real folder
    [InlineData(".././../home/alice/./vault", Home + "/vault")]
    [InlineData("sub/../../alice/vault", Home + "/vault")]
    public void ADanglingLinkWithARelativeTargetHoldingDotDotAndDot_IsDeniedAtItsWouldBeTarget(string target, string wouldBe)
    {
        var disk = Linux().Folder(Home + "/sub").Link(Ssh, target);
        Assert.Equal((wouldBe, "a dangling link"), DeniedLinks.Check(Ssh, disk.Lstat));

        var compiled = Compile(TargetOs.Linux, disk);
        var denied = Denied(compiled);
        Assert.Contains(wouldBe, denied);
        Assert.DoesNotContain(Ssh, denied);
        Assert.Empty(disk.Refused(denied));
        var change = Assert.Single(compiled.DeniedChanges);
        Assert.Equal(new DeniedPathChange(Ssh, wouldBe, "a dangling link"), change);
        Assert.Equal($"denied path {Ssh} is a dangling link: {wouldBe} is denied in its place", change.Describe());
        // Once the target appears, the link leads exactly to the denied place (a missing name before ".." never
        // resolves on the OS until it appears itself).
        disk.Folder(wouldBe);
        if (!target.Contains("gone")) Assert.Equal(wouldBe, disk.RealPath(Ssh));
    }

    [Theory]
    [InlineData("gone/./x", Home + "/gone/x")]
    [InlineData("gone/.", Home + "/gone")]
    [InlineData("./gone/./keys/.", Home + "/gone/keys")]
    public void ADotAfterTheMissingName_IsNeverEmitted(string target, string normalized)
    {
        // Seatbelt and Landlock match literal paths: the would-be target is emitted normal.
        var disk = Linux().Link(Ssh, target);
        Assert.Equal((normalized, "a dangling link"), DeniedLinks.Check(Ssh, disk.Lstat));
        Assert.True(DeniedLinks.IsNormal(normalized));
        // A trailing slash given is kept, still normal.
        Assert.Equal((normalized + "/", "a dangling link"), DeniedLinks.Check(Ssh + "/", disk.Lstat));

        var compiled = Compile(TargetOs.Linux, disk);
        var denied = Denied(compiled);
        Assert.Contains(normalized, denied);
        Assert.DoesNotContain(denied, d => !DeniedLinks.IsNormal(d));
        Assert.Empty(disk.Refused(denied));
        Assert.Empty(SandboxRequestInvariants.Check(compiled, Run(TargetOs.Linux, disk)));
        disk.Folder(normalized);
        Assert.Equal(normalized, disk.RealPath(Ssh));
    }

    // ---- absolute targets through a second link

    [Theory]
    [InlineData("/data/vol", "/data/vol/ssh")]       // the second link is valid
    [InlineData("/data/gone", "/data/gone/ssh")]     // the second link dangles too
    [InlineData("data/vol", "/data/vol/ssh")]        // relative second link (from /)
    [InlineData("../data/./vol/", "/data/vol/ssh")]  // .. above / stays at /
    public void ADanglingLinkToAnAbsoluteTargetThroughASecondLink_IsDeniedAtTheRealPlace(string second, string wouldBe)
    {
        var disk = Linux().Folder("/data/vol").Link(Ssh, "/vol/ssh").Link("/vol", second);
        Assert.Equal((wouldBe, "a dangling link"), DeniedLinks.Check(Ssh, disk.Lstat));
        var denied = Denied(Compile(TargetOs.Linux, disk));
        Assert.Contains(wouldBe, denied);
        Assert.Empty(disk.Refused(denied));
        disk.Folder(wouldBe);
        Assert.Equal(wouldBe, disk.RealPath(Ssh));
    }

    // ---- the 40-link limit

    private static Disk Chain(int links, string end)
    {
        var disk = Linux().Folder("/real/end");
        disk.Link(Ssh, links == 1 ? end : "/c/1");
        for (var i = 1; i < links; i++) disk.Link($"/c/{i}", i == links - 1 ? end : $"/c/{i + 1}");
        return disk;
    }

    [Fact]
    public void AChainOf40LinksIsFollowedAnd41IsALoop()
    {
        // 40 links to a missing name: denied at the would-be target (the OS follows 40).
        var forty = Chain(40, "/gone/end");
        Assert.Equal(Disk.Outcome.Missing, forty.Walk(Ssh).Outcome);
        Assert.Equal(("/gone/end", "a dangling link"), DeniedLinks.Check(Ssh, forty.Lstat));

        // 41: ELOOP on the OS, left out here.
        var fortyOne = Chain(41, "/gone/end");
        Assert.Equal(Disk.Outcome.Loop, fortyOne.Walk(Ssh).Outcome);
        var (emitted, why) = DeniedLinks.Check(Ssh, fortyOne.Lstat);
        Assert.Null(emitted);
        Assert.Contains("loop", why);

        // To a real folder: 40 kept as given (the sandbox resolves it), 41 left out (the OS cannot reach it either).
        Assert.Equal((Ssh, (string?)null), DeniedLinks.Check(Ssh, Chain(40, "/real/end").Lstat));
        Assert.Equal("/real/end", Chain(40, "/real/end").RealPath(Ssh));
        Assert.Null(DeniedLinks.Check(Ssh, Chain(41, "/real/end").Lstat).Emitted);

        // Through the compiler: only ~/.ssh is touched.
        var compiled = Compile(TargetOs.Linux, fortyOne);
        Assert.Equal(Baseline(TargetOs.Linux).Where(d => d != Ssh), Denied(compiled));
        Assert.Equal([Ssh], compiled.DeniedChanges.Select(c => c.Given));
    }

    // ---- loops: only that path is left out

    [Theory]
    [InlineData(TargetOs.Linux, "/.ssh", false)]
    [InlineData(TargetOs.Linux, "/.ssh", true)]
    [InlineData(TargetOs.Linux, "/.claude", false)]       // implicit denial (the CLI's config)
    [InlineData(TargetOs.Linux, "/.claude", true)]
    [InlineData(TargetOs.Linux, "/Documents", false)]     // a policy path
    [InlineData(TargetOs.Linux, "/Documents", true)]
    [InlineData(TargetOs.MacOS, "/.ssh", false)]          // implicit on macOS
    [InlineData(TargetOs.MacOS, "/.ssh", true)]
    [InlineData(TargetOs.MacOS, "/.claude", true)]
    public void ALoopLeavesOutThatPathOnlyAndTheRestOfTheListIsUnchanged(TargetOs os, string name, bool self)
    {
        var home = os == TargetOs.MacOS ? MacHome : Home;
        var path = home + name;
        var disk = (os == TargetOs.MacOS ? Mac() : Linux());
        if (self) disk.Link(path, path);
        else disk.Link(path, home + "/.other").Link(home + "/.other", name.TrimStart('/'));
        Assert.Equal(Disk.Outcome.Loop, disk.Walk(path).Outcome);

        var compiled = Compile(os, disk);
        var baseline = Baseline(os);
        Assert.Contains(path, baseline);
        Assert.Equal(baseline.Where(d => d != path), Denied(compiled));
        var change = Assert.Single(compiled.DeniedChanges);
        Assert.Equal(path, change.Given);
        Assert.Null(change.Emitted);
        Assert.Contains("loop", change.Why);
        Assert.Equal($"denied path {path} is {change.Why}: it is left out of the request", change.Describe());
        Assert.Empty(disk.Refused(Denied(compiled)));
        Assert.Empty(SandboxRequestInvariants.Check(compiled, Run(os, disk)));
    }

    // ---- a missing folder under a linked home

    [Theory]
    [InlineData("/data/alice")]
    [InlineData("../data/alice")]
    public void AMissingFolderUnderALinkedHome_IsKeptAsGiven(string homeTarget)
    {
        var disk = new Disk().Folder("/data/alice").Folder("/data/alice/src/proj").Link(Home, homeTarget);
        Assert.Equal((Ssh, (string?)null), DeniedLinks.Check(Ssh, disk.Lstat));
        Assert.Equal((Home + "/.config/gh", (string?)null), DeniedLinks.Check(Home + "/.config/gh", disk.Lstat));
        var compiled = Compile(TargetOs.Linux, disk);
        Assert.Empty(compiled.DeniedChanges);
        Assert.Equal(Baseline(TargetOs.Linux), Denied(compiled));
        Assert.Empty(disk.Refused(Denied(compiled)));
        // Created during the run, it is where the kept path says.
        disk.Folder("/data/alice/.ssh");
        Assert.Equal("/data/alice/.ssh", disk.RealPath(Ssh));
    }

    // ---- a dangling ancestor (rewritten, not left out)

    [Fact]
    public void ADanglingAncestor_IsRewrittenToItsWouldBeTarget_AndStaysDeniedWhenTheTargetAppears()
    {
        var gh = Home + "/.config/gh";
        var disk = Linux().Link(Home + "/.config", "/gone/config");
        var compiled = Compile(TargetOs.Linux, disk);
        var denied = Denied(compiled);
        Assert.Contains("/gone/config/gh", denied);
        Assert.DoesNotContain(gh, denied);
        Assert.Empty(disk.Refused(denied));
        var change = Assert.Single(compiled.DeniedChanges);
        Assert.Equal(new DeniedPathChange(gh, "/gone/config/gh", "a dangling link"), change);

        // Every way the place can appear during the run lands on the denied path.
        disk.Folder("/gone/config/gh");
        Assert.Equal("/gone/config/gh", disk.RealPath(gh));
        Assert.Contains(disk.RealPath(gh)!, denied);
        // Dropping it instead would deny nothing; the rewrite is the safer of the two. The list is otherwise unchanged.
        Assert.Equal(Baseline(TargetOs.Linux).Select(d => d == gh ? "/gone/config/gh" : d), denied);
    }

    // ---- a link mended between two requests

    [Fact]
    public void ALinkMendedBetweenTwoRequests_IsDeniedAtItsTargetThenKeptAsGiven()
    {
        var disk = Linux().Folder("/vault").Link(Ssh, "/vault/ssh");
        var first = Compile(TargetOs.Linux, disk);
        Assert.Contains("/vault/ssh", Denied(first));
        Assert.DoesNotContain(Ssh, Denied(first));

        // Mended during the first run: its denial already covers the place.
        disk.Folder("/vault/ssh");
        Assert.Contains(disk.RealPath(Ssh)!, Denied(first));

        // The next request looks again: the link is valid, kept as given, nothing logged.
        var second = Compile(TargetOs.Linux, disk);
        Assert.Contains(Ssh, Denied(second));
        Assert.DoesNotContain("/vault/ssh", Denied(second));
        Assert.Empty(second.DeniedChanges);
        Assert.Equal(Baseline(TargetOs.Linux), Denied(second));

        // Broken again: rewritten again.
        disk.Present.Remove("/vault/ssh");
        Assert.Contains("/vault/ssh", Denied(Compile(TargetOs.Linux, disk)));
    }

    // ---- kept as given

    [Theory]
    [InlineData("real")]
    [InlineData("valid link")]
    [InlineData("valid relative link")]
    [InlineData("missing")]
    [InlineData("missing below a real folder")]
    public void ARealFolderAValidLinkAndAPlainMissingPath_AreKeptAsGiven(string kind)
    {
        var disk = Linux().Folder("/keys/ssh");
        switch (kind)
        {
            case "real": disk.Folder(Ssh); break;
            case "valid link": disk.Link(Ssh, "/keys/ssh"); break;
            case "valid relative link": disk.Link(Ssh, "../../keys/./ssh"); break;
            case "missing below a real folder": disk.Folder(Home + "/.config"); break;
        }
        Assert.Equal((Ssh, (string?)null), DeniedLinks.Check(Ssh, disk.Lstat));
        Assert.Equal((Home + "/.config/gh", (string?)null), DeniedLinks.Check(Home + "/.config/gh", disk.Lstat));
        var compiled = Compile(TargetOs.Linux, disk);
        Assert.Empty(compiled.DeniedChanges);
        Assert.Equal(Baseline(TargetOs.Linux), Denied(compiled));
        Assert.Contains(disk.Asked, a => a == Ssh);
    }

    // ---- trailing slash

    [Theory]
    [InlineData("real")]
    [InlineData("valid link")]
    [InlineData("missing")]
    public void ATrailingSlashOnAKeptPath_IsNeverStripped(string kind)
    {
        var disk = Linux().Folder("/keys/ssh");
        if (kind == "real") disk.Folder(Ssh);
        if (kind == "valid link") disk.Link(Ssh, "/keys/ssh");
        Assert.Equal((Ssh + "/", (string?)null), DeniedLinks.Check(Ssh + "/", disk.Lstat));
        // Two trailing slashes are not normal: emitted resolved, with one slash (through a valid link, its real place).
        var resolved = kind == "valid link" ? "/keys/ssh/" : Ssh + "/";
        Assert.Equal((resolved, "a path not in normal form"), DeniedLinks.Check(Ssh + "//", disk.Lstat));
        var (denied, changes) = DeniedLinks.Apply([Ssh + "/", "/etc/x/"], disk.Lstat, new PolicyPaths(TargetOs.Linux, Home));
        Assert.Equal([Ssh + "/", "/etc/x/"], denied);
        Assert.Empty(changes);
    }

    [Fact]
    public void ATrailingSlashOnARewrittenPath_IsKept_AndTheCompilerNormalizesEveryPathBeforeTheWalk()
    {
        // The slash comes from the given path only: a link target's own trailing slash adds none.
        var disk = Linux().Folder("/vault").Link(Ssh, "/vault/ssh");
        Assert.Equal(("/vault/ssh/", "a dangling link"), DeniedLinks.Check(Ssh + "/", disk.Lstat));
        Assert.Equal(("/vault/ssh", "a dangling link"), DeniedLinks.Check(Ssh, disk.Lstat));
        var slashed = Linux().Folder("/vault").Link(Ssh, "/vault/ssh/");
        Assert.Equal(("/vault/ssh", "a dangling link"), DeniedLinks.Check(Ssh, slashed.Lstat));
        Assert.Equal(("/vault/ssh/", "a dangling link"), DeniedLinks.Check(Ssh + "/", slashed.Lstat));
        // A dangling ancestor with a trailing slash: the missing names and the one slash.
        var ancestor = Linux().Link(Home + "/.config", "/gone/config");
        Assert.Equal(("/gone/config/gh/", "a dangling link"), DeniedLinks.Check(Home + "/.config/gh/", ancestor.Lstat));
        var (list, changes) = DeniedLinks.Apply([Ssh + "/"], disk.Lstat, new PolicyPaths(TargetOs.Linux, Home));
        Assert.Equal(["/vault/ssh/"], list);
        Assert.Equal(new DeniedPathChange(Ssh + "/", "/vault/ssh/", "a dangling link"), Assert.Single(changes));

        var global = PolicyFixtures.Global with
        {
            Filesystem = PolicyFixtures.Global.Filesystem with { Denied = ["~/.ssh/", "~/.aws/"] },
        };
        var compiled = Compile(TargetOs.Linux, disk, global);
        Assert.Contains("/vault/ssh", Denied(compiled));
        Assert.Contains(Home + "/.aws", Denied(compiled));
        Assert.DoesNotContain(Denied(compiled), d => d.Length > 1 && d.EndsWith('/'));
        Assert.Equal(Ssh, Assert.Single(compiled.DeniedChanges).Given);
    }

    // ---- a would-be target inside or equal to a grant

    [Fact]
    public void ADanglingPolicyDenialWhoseTargetIsInsideAGrant_StaysDenied()
    {
        var disk = Linux().Link(Ssh, Home + "/src/proj/keys");
        var compiled = Compile(TargetOs.Linux, disk, WithGrant("~/src/proj"));
        Assert.Contains(Home + "/src/proj", List(compiled, "readwritePaths"));
        Assert.Contains(Home + "/src/proj/keys", Denied(compiled)); // deny > read/write in the sandbox
        Assert.Empty(disk.Refused(Denied(compiled)));
    }

    [Fact]
    public void ADanglingPolicyDenialWhoseTargetEqualsAGrant_RefusesTheRun()
    {
        // Never dropped, never denied as the grant: the run is refused, naming the denied path and its target.
        var disk = Linux().Folder(Home + "/src").Link(Ssh, Home + "/src/new");
        var e = Assert.Throws<DeniedPathRefusedException>(() => Compile(TargetOs.Linux, disk, WithGrant("~/src/new")));
        Assert.IsAssignableFrom<InvalidOperationException>(e);
        var reason = Assert.Single(e.Reasons);
        Assert.StartsWith($"denied path {Ssh} is a dangling link onto {Home}/src/new (a read/write grant): ", reason);
        Assert.Contains($"take {Ssh} out of the deny list", reason);
        Assert.Contains(reason, e.Message);
    }

    [Fact]
    public void ADanglingImplicitDenialWhoseTargetIsInsideAGrant_RefusesTheRun()
    {
        var disk = Linux().Folder(Home + "/src").Link(Home + "/.claude", Home + "/src/proj/claude");
        var global = WithGrant("~/src/proj");
        var e = Assert.Throws<InvalidOperationException>(() => Compile(TargetOs.Linux, disk, global));
        Assert.Contains("overlaps", e.Message);
        Assert.Contains(Home + "/src/proj/claude", e.Message);
        // Without the link the same policy compiles: the refusal is the rewrite's.
        Compile(TargetOs.Linux, Linux().Folder(Home + "/src"), global);
    }

    [Theory]
    [InlineData(TargetOs.Linux, "/.claude")]
    [InlineData(TargetOs.Linux, "/.claude/")]
    [InlineData(TargetOs.MacOS, "/.claude")]
    [InlineData(TargetOs.MacOS, "/.ssh")]
    public void ADanglingImplicitDenialWhoseTargetEqualsAGrant_RefusesTheRun(TargetOs os, string name)
    {
        // Once left out (the run started with the target read/write); now refused, as the first walk did.
        var home = os == TargetOs.MacOS ? MacHome : Home;
        var given = home + name;
        var disk = (os == TargetOs.MacOS ? Mac() : Linux()).Folder(home + "/src").Link(home + name.TrimEnd('/'), home + "/src/new" + (name.EndsWith('/') ? "/" : ""));
        var e = Assert.ThrowsAny<InvalidOperationException>(() => Compile(os, disk, WithGrant("~/src/new")));
        Assert.Contains(home + name.TrimEnd('/'), e.Message);
        Assert.Contains(home + "/src/new", e.Message);
        // The walk itself, given the listed form (with and without its trailing slash), names the path and the grant.
        foreach (var form in new[] { given, given.TrimEnd('/'), given.TrimEnd('/') + "/" })
        {
            var r = Assert.Throws<DeniedPathRefusedException>(() => DeniedLinks.Apply([form], disk.Lstat, new PolicyPaths(os, home),
                [(home + "/src/new", "a read/write grant")]));
            Assert.StartsWith($"denied path {form} is a dangling link onto {home}/src/new (a read/write grant)", Assert.Single(r.Reasons));
        }
        // Once the run would create it, the implicitly denied path is the granted folder: so it must never start.
        disk.Folder(home + "/src/new");
        Assert.Equal(home + "/src/new", disk.RealPath(home + name.TrimEnd('/')));
        // Valid now (the folder exists): still refused (a valid link's real target).
        Assert.ThrowsAny<InvalidOperationException>(() => Compile(os, disk, WithGrant("~/src/new")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheAppsCredentialFolderOntoAGrant_RefusesTheRun(bool valid)
    {
        // The app's own credential folder (an implicit denial), dangling or valid.
        var credentials = Run(TargetOs.Linux, null).Layout.CredentialDir;
        var disk = Linux().Folder(Home + "/src").Link(credentials, Home + "/src/new");
        if (valid) disk.Folder(Home + "/src/new");
        var e = Assert.Throws<DeniedPathRefusedException>(() => Compile(TargetOs.Linux, disk, WithGrant("~/src/new")));
        var reason = Assert.Single(e.Reasons);
        Assert.StartsWith($"denied path {credentials} {(valid ? "is a link to" : "is a dangling link onto")} {Home}/src/new (a read/write grant)", reason);
    }

    [Fact]
    public void MacKeychainsDanglingOntoAGrant_StillRefusesTheRun()
    {
        var disk = Mac().Link(Keychains, MacHome + "/src/new");
        var e = Assert.ThrowsAny<InvalidOperationException>(() => Compile(TargetOs.MacOS, disk, WithGrant("~/src/new")));
        Assert.Contains("Keychains", e.Message);
        Assert.Contains(MacHome + "/src/new", e.Message);
    }

    // ---- targets that resolve to /, the home or the app root

    [Theory]
    [InlineData("/")]
    [InlineData(Home)]
    [InlineData("..")]
    [InlineData(App)]
    [InlineData("./.local/share/yawble")]
    public void AValidLinkToTheRootTheHomeOrTheAppRoot_IsNotRewritten(string target)
    {
        var disk = Linux().Link(Ssh, target);
        Assert.Equal((Ssh, (string?)null), DeniedLinks.Check(Ssh, disk.Lstat));
    }

    [Theory]
    [InlineData("gone/..", Home)]
    [InlineData("gone/../..", "/home")]
    [InlineData("gone/../../..", "/")]
    [InlineData("/gone/..", "/")]
    [InlineData("/gone/../home/alice", Home)]
    [InlineData("gone/../.local/share/yawble", App)]
    [InlineData("gone/../src/proj", Home + "/src/proj")]
    [InlineData("gone/../../../../x", "/x")]
    [InlineData("gone/../vault", Home + "/vault")]
    [InlineData("./gone/./../.ssh2", Home + "/.ssh2")]
    [InlineData("/data/gone/../../home/alice/", Home)]
    public void ADanglingLinkWithAMissingNameThenDotDot_IsLeftOutAndLogged(string target, string lexical)
    {
        // To the OS the link dangles (realpath stops at the missing name); there is no would-be form to deny.
        var disk = Linux().Folder("/data").Link(Ssh, target);
        Assert.Equal(Disk.Outcome.Missing, disk.Walk(Ssh).Outcome);
        // PolicyPaths.Normalize gives null above / (the "/x" row); the OS form is /x.
        Assert.Equal(lexical, new PolicyPaths(TargetOs.Linux, Home).Normalize((target.StartsWith('/') ? "" : Home + "/") + target) ?? "/x");
        var (emitted, why) = DeniedLinks.Check(Ssh, disk.Lstat);
        Assert.Null(emitted);
        Assert.StartsWith("a missing folder followed by ..", why);
        Assert.DoesNotContain("climbs above the root", why);
        Assert.Null(DeniedLinks.Check(Ssh + "/", disk.Lstat).Emitted);

        var compiled = Compile(TargetOs.Linux, disk, WithGrant("~/src/proj"));
        var denied = Denied(compiled);
        var change = Assert.Single(compiled.DeniedChanges);
        Assert.Equal(Ssh, change.Given);
        Assert.Null(change.Emitted);
        Assert.Equal($"denied path {Ssh} is {change.Why}: it is left out of the request", change.Describe());
        Assert.DoesNotContain(Ssh, denied);
        Assert.DoesNotContain(denied, d => d is "/" or "/home" or "/home/" or Home or App || d.TrimEnd('/') == Home + "/src/proj" || d == lexical);
        Assert.Equal(Baseline(TargetOs.Linux, WithGrant("~/src/proj")).Where(d => d != Ssh), denied);
        Assert.Contains(Home + "/src/proj", List(compiled, "readwritePaths"));
        Assert.Empty(disk.Refused(denied));
        Assert.Empty(SandboxRequestInvariants.Check(compiled, Run(TargetOs.Linux, disk)));
    }

    [Theory]
    [InlineData("../../../../../x")]
    [InlineData("../../../../../../../../x")]
    [InlineData("/../../x")]
    [InlineData("./../.././../../../x/")]
    public void DotDotAtTheRootStaysAtTheRoot_ThroughRealFolders(string target)
    {
        // Dangling: denied at /x, as the OS resolves it once /x appears; no "climbs above the root" anywhere.
        var disk = Linux().Link(Ssh, target);
        Assert.Equal(("/x", "a dangling link"), DeniedLinks.Check(Ssh, disk.Lstat));
        var compiled = Compile(TargetOs.Linux, disk);
        Assert.Contains("/x", Denied(compiled));
        Assert.DoesNotContain(compiled.DeniedChanges, c => c.Why.Contains("climbs"));
        Assert.Empty(disk.Refused(Denied(compiled)));
        disk.Folder("/x");
        Assert.Equal("/x", disk.RealPath(Ssh));
        // Valid now: kept as given.
        Assert.Equal((Ssh, (string?)null), DeniedLinks.Check(Ssh, disk.Lstat));
        // The given path itself climbing above /: resolved, not left out.
        Assert.Equal(("/x", "a path not in normal form"), DeniedLinks.Check("/../../x", disk.Lstat));
        Assert.Equal((null, "a path not in normal form that resolves to the root"), DeniedLinks.Check("/../..", disk.Lstat));
    }

    // ---- Apply's never list: a rewrite is never /, the home, the app root or a grant

    private const string Grant = Home + "/src/proj";
    private static readonly string[] Never = [Home, App, Grant];

    /// <summary>The fixture machine with links to the home, /, the app root and the grant.</summary>
    private static Disk Linked() => Linux()
        .Link(Home + "/lhome", Home).Link(Home + "/lhome2", "..//alice/./").Link("/lroot", "/")
        .Link(Home + "/lapp", ".local/share/yawble").Link(Home + "/lproj", "src/proj");

    [Theory]
    [InlineData(Home + "/.", Home)]
    [InlineData(Home + "/./", Home)]
    [InlineData(Home + "//", Home)]
    [InlineData("//home/alice", Home)]
    [InlineData("/home/./alice", Home)]
    [InlineData("/home//alice/", Home)]
    [InlineData("/./home/alice/.", Home)]
    [InlineData(Home + "/src/..", Home)]
    [InlineData(Home + "/src/proj/../..", Home)]
    [InlineData("/lroot/home/alice/.", Home)]
    [InlineData(Home + "/lhome/.", Home)]
    [InlineData(Home + "/lhome//", Home)]
    [InlineData(Home + "/lhome2/.", Home)]
    [InlineData(Home + "/lhome/lhome/lhome/./", Home)]
    [InlineData(Home + "/lapp/.", App)]
    [InlineData(Home + "/.local/share//yawble", App)]
    [InlineData(Home + "/.local/share/yawble/./", App)]
    [InlineData(Home + "/lproj/.", Grant)]
    [InlineData(Home + "/lproj//", Grant)]
    [InlineData(Home + "/src/./proj", Grant)]
    [InlineData(Home + "/lhome/src/proj/.", Grant)]
    [InlineData(Home + "/src/proj/../proj", Grant)]
    public void ANonNormalGivenPathLandingOnTheHomeTheAppRootOrAGrant_RefusesTheRun(string given, string landing)
    {
        var disk = Linked();
        var (emitted, why) = DeniedLinks.Check(given, disk.Lstat);
        Assert.Equal(landing, emitted!.Length > 1 ? emitted.TrimEnd('/') : emitted);
        Assert.Equal("a path not in normal form", why);

        // Never dropped, never denied as that place: the whole run is refused; the other path does not hide it.
        var e = Assert.Throws<DeniedPathRefusedException>(() =>
            DeniedLinks.Apply([given, "/etc/shadow"], disk.Lstat, new PolicyPaths(TargetOs.Linux, Home), Never));
        var reason = Assert.Single(e.Reasons);
        var how = given.Contains("/l") ? "is a link to" : "resolves to";
        var what = landing == Home ? "the home" : "the app root or a grant";
        Assert.StartsWith($"denied path {given} {how} {landing} ({what}): ", reason);
        Assert.Contains($"take {given} out of the deny list", reason);
    }

    [Theory]
    [InlineData("/.")]
    [InlineData("//")]
    [InlineData("/./")]
    [InlineData("/..")]
    [InlineData("/../")]
    [InlineData("/home/..")]
    [InlineData("/home/alice/../../")]
    [InlineData("/lroot/.")]
    [InlineData("/lroot//")]
    [InlineData("/lroot/lroot/..")]
    public void ANonNormalGivenPathResolvingToTheRoot_RefusesTheRun(string given)
    {
        var disk = Linked();
        var e = Assert.Throws<DeniedPathRefusedException>(() =>
            DeniedLinks.Apply([given], disk.Lstat, new PolicyPaths(TargetOs.Linux, Home), Never));
        var how = given.Contains("lroot") ? "is a link to" : "resolves to";
        Assert.StartsWith($"denied path {given} {how} / (the root): ", Assert.Single(e.Reasons));
        Assert.DoesNotContain("climbs", e.Message);
    }

    [Fact]
    public void AMissingNameThenDotDotOnTheWayToTheRoot_IsStillLeftOut()
    {
        // ~/lroot does not exist (only /lroot does): a missing name followed by .., no place to deny, not refused.
        var disk = Linked();
        var (list, changes) = DeniedLinks.Apply([Home + "/lroot/../.."], disk.Lstat, new PolicyPaths(TargetOs.Linux, Home), Never);
        Assert.Empty(list);
        Assert.StartsWith("a missing folder followed by ..", Assert.Single(changes).Why);
    }

    [Theory]
    [InlineData("/l/", Home + "/")]
    [InlineData("/l", Home)]
    [InlineData("/lapp", App)]
    [InlineData("/lapp/", App + "/")]
    [InlineData("/lgrant/", Grant + "/")]
    [InlineData("/lgrant", Grant)]
    [InlineData("/lnest/", Home + "/")]
    public void ADanglingLinkLandingOnTheHomeTheAppRootOrAGrant_RefusesTheRun(string given, string wouldBe)
    {
        // Only possible while that place is missing on the disk (a dangling link's target is missing): here /home is
        // real but alice is not.
        var disk = new Disk().Folder("/home/bob").Link("/l", "/home/alice/").Link("/lapp", "//home/alice/./.local/share/yawble")
            .Link("/lgrant", "home/alice/src/proj").Link("/lnest", "/l");
        Assert.Equal((wouldBe, "a dangling link"), DeniedLinks.Check(given, disk.Lstat));
        var e = Assert.Throws<DeniedPathRefusedException>(() => DeniedLinks.Apply([given], disk.Lstat, new PolicyPaths(TargetOs.Linux, Home), Never));
        var bare = wouldBe.TrimEnd('/');
        Assert.StartsWith($"denied path {given} is a dangling link onto {bare} ({(bare == Home ? "the home" : "the app root or a grant")}): ", Assert.Single(e.Reasons));
        // The never list given in a non-normal spelling (home and grants with a trailing slash): still refused.
        Assert.Throws<DeniedPathRefusedException>(() =>
            DeniedLinks.Apply([given], disk.Lstat, new PolicyPaths(TargetOs.Linux, Home + "/"), [App + "/", Grant + "/"]));
    }

    [Theory]
    [InlineData(Home, "the home")]
    [InlineData("/", "the root")]
    [InlineData(App, "the app root")]
    [InlineData(Grant, "a grant")]
    public void AValidLinkToTheHomeTheRootTheAppRootOrAGrant_ThroughTheProductionCanonicaliser_RefusesTheRun(string target, string what)
    {
        // Once denied as that place. Now the merger compares each denial as given with its canonical form.
        var disk = Linux().Link(Ssh, target);
        string Canon(string p) => disk.RealPath(p) ?? p;
        var e = Assert.Throws<PolicyException>(() =>
            SandboxRequestCompiler.Compile(WithGrant("~/src/proj"), null, null, Run(TargetOs.Linux, disk), Canon));
        Assert.Contains(e.Errors, r => r.StartsWith($"filesystem: the denied '{Ssh}' is a link to '{target}' ({what})", StringComparison.Ordinal));
        // Without the walk (no lstat), the same.
        Assert.Throws<PolicyException>(() =>
            SandboxRequestCompiler.Compile(WithGrant("~/src/proj"), null, null, Run(TargetOs.Linux, null), Canon));
    }

    [Fact]
    public void OnMacOS_TheNeverListIgnoresCase()
    {
        var disk = Mac().Link("/l", "/users/ALICE").Link("/k", "/USERS/alice/library/application support/yawble");
        var paths = new PolicyPaths(TargetOs.MacOS, MacHome);
        var e = Assert.Throws<DeniedPathRefusedException>(() => DeniedLinks.Apply(["/l", "/k/", MacHome + "/Library/."], disk.Lstat, paths,
            [MacHome, MacHome + "/Library/Application Support/Yawble"]));
        // Both links named, each with its own target; the plain ~/Library/. is not a place and is not named.
        Assert.Equal(2, e.Reasons.Count);
        Assert.StartsWith("denied path /l ", e.Reasons[0]);
        Assert.StartsWith("denied path /k/ ", e.Reasons[1]);
        Assert.DoesNotContain(e.Reasons, r => r.Contains("Library/."));
    }

    [Fact]
    public void TheCompilerFillsTheNeverListWithTheHomeTheAppRootAndEveryGrant()
    {
        // A dangling ~/.ssh whose would-be target is a (missing) read/write grant: refused, named as a read/write grant.
        var disk = Linux().Folder(Home + "/src").Link(Ssh, Home + "/src/new/");
        var e = Assert.Throws<DeniedPathRefusedException>(() => Compile(TargetOs.Linux, disk, WithGrant("~/src/new")));
        Assert.StartsWith($"denied path {Ssh} is a dangling link onto {Home}/src/new (a read/write grant)", Assert.Single(e.Reasons));

        // A read-only grant (an implicit one of the layout) the same, named as a read-only grant.
        var ro = Compile(TargetOs.Linux, null).Request["filesystem"]!["readonlyPaths"]!.AsArray().Select(n => n!.GetValue<string>())
            .First(p => p.Length > 1 && !Linux().Present.Any(x => x.StartsWith(p, StringComparison.Ordinal)));
        var roDisk = Linux().Link(Ssh, ro);
        var r = Assert.Throws<DeniedPathRefusedException>(() => Compile(TargetOs.Linux, roDisk));
        Assert.StartsWith($"denied path {Ssh} is a dangling link onto {ro.TrimEnd('/')} (a read-only grant)", Assert.Single(r.Reasons));
        // The home and the app root named as such.
        var h = Assert.Throws<DeniedPathRefusedException>(() => Compile(TargetOs.Linux, Linux().Link(Ssh, "..//alice/.")));
        Assert.StartsWith($"denied path {Ssh} is a link to {Home} (the home)", Assert.Single(h.Reasons));
        var a = Assert.Throws<DeniedPathRefusedException>(() => Compile(TargetOs.Linux, Linux().Link(Ssh, ".local/share/yawble/")));
        Assert.StartsWith($"denied path {Ssh} is a link to {App} (the app root)", Assert.Single(a.Reasons));
    }

    // ---- a rewrite onto the PARENT of a grant (left open by the fix)

    [Theory]
    [InlineData("src")]
    [InlineData("src/")]
    [InlineData("./src/.")]
    [InlineData("/home/alice/src")]
    public void ARewriteOntoTheParentOfAMissingGrant_DeniesThatParent_TheGrantNamesNoPlaceYet(string target)
    {
        // A dangling link's would-be target is missing, so it can be the parent only of a grant that is missing too:
        // never of the home, the app root or an existing grant. Deny wins over the grant in the sandbox (as for a
        // target inside a grant), so the missing grant cannot be made during the run; nothing denied becomes readable.
        var disk = new Disk().Folder(Home).Folder(App).Link(Ssh, target);
        var compiled = Compile(TargetOs.Linux, disk, WithGrant("~/src/proj"));
        Assert.Contains(Home + "/src", Denied(compiled));
        Assert.Contains(Grant, List(compiled, "readwritePaths"));
        Assert.Equal(Disk.Outcome.Missing, disk.Walk(Grant).Outcome);
        Assert.Empty(disk.Refused(Denied(compiled)));
    }

    [Theory]
    [InlineData("a")]
    [InlineData("../../x/y")]
    [InlineData("/data/vol/x/")]
    [InlineData("gone/./x/.")]
    [InlineData("/lroot/home/bob")]
    [InlineData("../bob/")]
    public void ADanglingLinksWouldBeTarget_NeverHoldsAnythingThatExists(string target)
    {
        // Why the parent of the home, the app root or an existing grant is out of reach: the walk stops at the first
        // missing name, so nothing real lies at or below what it emits.
        var disk = Linux().Folder("/data/vol").Link("/lroot", "/").Link(Ssh, target);
        disk.Present.Remove("/home/bob");
        var (emitted, why) = DeniedLinks.Check(Ssh, disk.Lstat);
        if (emitted is null) { Assert.NotNull(why); return; }
        Assert.Equal("a dangling link", why);
        Assert.Equal(Disk.Outcome.Missing, disk.Walk(emitted).Outcome);
        Assert.DoesNotContain(disk.Present.Concat(disk.Links.Keys), p => p == emitted.TrimEnd('/') || p.StartsWith(emitted.TrimEnd('/') + "/", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("src")]
    [InlineData("/home/alice/src/")]
    public void AnImplicitDenialRewrittenOntoTheParentOfAGrant_RefusesTheRun(string target)
    {
        var disk = new Disk().Folder(Home).Folder(App).Link(Home + "/.claude", target);
        var e = Assert.Throws<InvalidOperationException>(() => Compile(TargetOs.Linux, disk, WithGrant("~/src/proj")));
        Assert.Contains("overlaps", e.Message);
    }

    // ---- SandboxRequestInvariants: every Linux and macOS path absolute and normal

    [Theory]
    [InlineData("/", true)]
    [InlineData("/a", true)]
    [InlineData("/a/", true)]
    [InlineData("/a/b/...", true)]
    [InlineData("/a/.b/c..", true)]
    [InlineData("//", false)]
    [InlineData("/a//", false)]
    [InlineData("//a", false)]
    [InlineData("/a//b", false)]
    [InlineData("/.", false)]
    [InlineData("/./", false)]
    [InlineData("/..", false)]
    [InlineData("/a/.", false)]
    [InlineData("/a/./b", false)]
    [InlineData("/a/../b", false)]
    [InlineData("/a/..", false)]
    [InlineData("/a/../", false)]
    [InlineData("a/b", false)]
    [InlineData("", false)]
    [InlineData("~/x", false)]
    [InlineData(@"C:\x", false)]
    public void IsNormal(string path, bool normal) => Assert.Equal(normal, DeniedLinks.IsNormal(path));

    public static TheoryData<TargetOs, string, string> NotNormal()
    {
        var data = new TheoryData<TargetOs, string, string>();
        foreach (var os in new[] { TargetOs.Linux, TargetOs.MacOS })
            foreach (var key in new[] { "deniedPaths", "readonlyPaths", "readwritePaths" })
                foreach (var bad in new[] { "/opt/./tool", "/opt/tool/.", "/opt/../tool", "/opt/tool/..", "//opt/tool", "/opt//tool", "/opt/tool//", "opt/tool", "/opt/tool/./" })
                    data.Add(os, key, bad);
        return data;
    }

    private static (CompiledRun Compiled, RunSpec Run) Plain(TargetOs os)
    {
        var disk = os == TargetOs.MacOS ? Mac() : os == TargetOs.Linux ? Linux() : null;
        return (Compile(os, disk), Run(os, disk));
    }

    private static List<string> Problems(TargetOs os, string key, string added)
    {
        var (compiled, run) = Plain(os);
        var request = (JsonObject)compiled.Request.DeepClone();
        request["filesystem"]![key]!.AsArray().Add(added);
        return SandboxRequestInvariants.CheckRequest(request, run, null, compiled.DeniedChanges).ToList();
    }

    [Theory]
    [MemberData(nameof(NotNormal))]
    public void TheInvariantsRefuseAPathNotInNormalForm(TargetOs os, string key, string bad)
    {
        Assert.Contains(Problems(os, key, bad), p => p == $"filesystem.{key}: '{bad}' is not an absolute normal path (no '.', '..' or '//')");
    }

    [Theory]
    [InlineData(TargetOs.Linux, "deniedPaths")]
    [InlineData(TargetOs.Linux, "readonlyPaths")]
    [InlineData(TargetOs.Linux, "readwritePaths")]
    [InlineData(TargetOs.MacOS, "deniedPaths")]
    [InlineData(TargetOs.MacOS, "readonlyPaths")]
    [InlineData(TargetOs.MacOS, "readwritePaths")]
    public void TheInvariantsAllowOneTrailingSlash_AndTheCompiledRequestIsNormal(TargetOs os, string key)
    {
        Assert.DoesNotContain(Problems(os, key, "/opt/tool/"), p => p.Contains("normal path"));
        var (compiled, run) = Plain(os);
        Assert.Empty(SandboxRequestInvariants.Check(compiled, run));
        Assert.All(List(compiled, key), p => Assert.True(DeniedLinks.IsNormal(p), p));
    }

    [Theory]
    [InlineData("deniedPaths", @"C:\Users\alice\.\x")]
    [InlineData("readonlyPaths", @"C:\tools\..\x")]
    [InlineData("readwritePaths", @"C:\work\\x\")]
    public void WindowsPathsAreNotHeldToTheUnixForm(string key, string path)
    {
        Assert.DoesNotContain(Problems(TargetOs.Windows, key, path), p => p.Contains("normal path"));
        var (compiled, run) = Plain(TargetOs.Windows);
        Assert.DoesNotContain(SandboxRequestInvariants.Check(compiled, run), p => p.Contains("normal path"));
    }

    [Theory]
    [InlineData("/")]
    [InlineData(Home)]
    [InlineData(Home + "/")]
    [InlineData(App)]
    [InlineData(App + "/")]
    public void TheInvariantsRefuseAForgedRewriteOntoTheRootTheHomeOrTheAppRoot(string onto)
    {
        var (compiled, run) = Plain(TargetOs.Linux);
        var request = (JsonObject)compiled.Request.DeepClone();
        request["filesystem"]!["deniedPaths"]!.AsArray().Add(onto);
        var forged = new[] { new DeniedPathChange(Home + "/Documents", onto, "a dangling link") };
        Assert.Contains(SandboxRequestInvariants.CheckRequest(request, run, null, forged), p => p.Contains("which is never denied"));
    }

    [Fact]
    public void TheInvariantsRefuseAForgedRewriteOntoAGrant()
    {
        var (compiled, run) = Plain(TargetOs.Linux);
        var grant = List(compiled, "readwritePaths").First();
        var request = (JsonObject)compiled.Request.DeepClone();
        request["filesystem"]!["deniedPaths"]!.AsArray().Add(grant + "/");
        var forged = new[] { new DeniedPathChange(Ssh, grant + "/", "a dangling link") };
        Assert.Contains(SandboxRequestInvariants.CheckRequest(request, run, null, forged), p => p.Contains("which is never denied"));
    }

    // ---- a given path not in normal form

    [Theory]
    [InlineData("/etc//shadow", "/etc/shadow")]                  // real
    [InlineData("/etc/./shadow/", "/etc/shadow/")]
    [InlineData(Home + "/src/./other", Home + "/src/other")]     // missing
    [InlineData(Home + "//.aws/", Home + "/.aws/")]
    [InlineData(Home + "/lproj/../.aws", Home + "/src/.aws")]    // .. after a link: the link's real parent
    [InlineData(Home + "/lhome/./.aws", Home + "/.aws")]
    [InlineData("/../../etc/shadow", "/etc/shadow")]
    public void ANonNormalGivenPath_IsEmittedResolved(string given, string resolved)
    {
        var disk = Linked().Folder("/etc/shadow");
        Assert.Equal((resolved, "a path not in normal form"), DeniedLinks.Check(given, disk.Lstat));
        var (list, changes) = DeniedLinks.Apply([given], disk.Lstat, new PolicyPaths(TargetOs.Linux, Home), Never);
        Assert.Equal([resolved], list);
        Assert.Equal($"denied path {given} is a path not in normal form: {resolved} is denied in its place", Assert.Single(changes).Describe());
    }

    // ---- macOS: ~/Library/Keychains

    [Fact]
    public void MacKeychainsDangling_IsDeniedAtItsTarget()
    {
        var disk = Mac().Folder("/Volumes/safe").Link(Keychains, "/Volumes/safe/keychains");
        var compiled = Compile(TargetOs.MacOS, disk);
        Assert.Contains("/Volumes/safe/keychains", Denied(compiled));
        Assert.DoesNotContain(Keychains, Denied(compiled));
        Assert.Empty(SandboxRequestInvariants.Check(compiled, Run(TargetOs.MacOS, disk)));
        Assert.Empty(disk.Refused(Denied(compiled)));

        // A request that lost the rewritten form is refused by the invariants.
        var request = (JsonObject)compiled.Request.DeepClone();
        var list = request["filesystem"]!["deniedPaths"]!.AsArray();
        list.Remove(list.First(n => n!.GetValue<string>() == "/Volumes/safe/keychains"));
        var problems = SandboxRequestInvariants.CheckRequest(request, Run(TargetOs.MacOS, disk), null, compiled.DeniedChanges);
        Assert.Contains(problems, p => p.Contains("Keychains"));
        Assert.Contains(problems, p => p.Contains("/Volumes/safe/keychains"));
    }

    [Theory]
    [InlineData("self loop")]
    [InlineData("two-link loop")]
    [InlineData("41 links")]
    [InlineData("unreadable")]
    public void MacKeychainsLeftOut_RefusesTheRun(string kind)
    {
        var disk = Mac();
        switch (kind)
        {
            case "self loop": disk.Link(Keychains, Keychains); break;
            case "two-link loop": disk.Link(Keychains, MacHome + "/k2").Link(MacHome + "/k2", Keychains); break;
            case "41 links":
                disk.Link(Keychains, "/c/1");
                for (var i = 1; i < 41; i++) disk.Link($"/c/{i}", i == 40 ? "/gone" : $"/c/{i + 1}");
                break;
            case "unreadable": disk.Folder("/locked").Link(Keychains, "/locked/k"); disk.Unreadable.Add("/locked"); break;
        }
        Assert.Null(DeniedLinks.Check(Keychains, disk.Lstat).Emitted);
        // Fail closed: SecurityServer is looked up, so ~/Library/Keychains must be denied in some form.
        var e = Assert.Throws<InvalidOperationException>(() => Compile(TargetOs.MacOS, disk));
        Assert.Contains("Keychains", e.Message);
    }

    [Fact]
    public void ForgedChangesCannotExcuseAMissingImplicitDenial_OnWindows()
    {
        var run = Run(TargetOs.Windows, null);
        var compiled = SandboxRequestCompiler.Compile(PolicyFixtures.Global, null, null, run);
        var forged = compiled with { DeniedChanges = [new DeniedPathChange(@"C:\Users\alice\.ssh", null, "a link loop")] };
        Assert.Contains(SandboxRequestInvariants.Check(forged, run), p => p.Contains("never rewritten or left out on Windows"));
        Assert.Contains(SandboxRequestInvariants.CheckRequest(compiled.Request, run, null, forged.DeniedChanges),
            p => p.Contains("never rewritten or left out on Windows"));
    }

    // ---- Windows

    [Fact]
    public void AWindowsRequest_IsNeverWalked_AndOneWithDeniedChangesIsRefused()
    {
        var asked = new List<string>();
        var run = PolicyFixtures.Run(TargetOs.Windows, CredentialMode.ClaudeSubscription) with
        {
            DeniedLstat = p => { asked.Add(p); return PathEntry.LinkTo(p); }, // everything a self-loop
        };
        var compiled = SandboxRequestCompiler.Compile(PolicyFixtures.Global, null, null, run);
        Assert.Empty(asked);
        Assert.Empty(compiled.DeniedChanges);
        Assert.Equal(SandboxRequestCompiler.Compile(PolicyFixtures.Global, null, null, run with { DeniedLstat = null }).RequestJson, compiled.RequestJson);

        foreach (var change in new[]
        {
            new DeniedPathChange(@"C:\Users\alice\.ssh", @"C:\gone\ssh", "a dangling link"),
            new DeniedPathChange(@"C:\Users\alice\Documents", null, "a link loop"),
        })
        {
            var withChange = compiled with { DeniedChanges = [change] };
            Assert.Contains(SandboxRequestInvariants.Check(withChange, run), p => p.Contains("Windows"));
        }
    }

    // ---- the policy dry run

    [Fact]
    public void ThePolicyDryRunWithABrokenDotfileLink_SavesOnLinuxAndMacOS()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the dry run walks the real disk only for a Linux or macOS layout on its own host");
        var dir = HostPathCanonicalizer.Canonicalize(Directory.CreateTempSubdirectory("yawble-943-").FullName);
        try
        {
            var dangling = Path.Combine(dir, "dotfile");
            var loop = Path.Combine(dir, "loop");
            var under = Path.Combine(dir, "config", "gh");
            File.CreateSymbolicLink(dangling, Path.Combine(dir, "gone", "dotfile"));
            File.CreateSymbolicLink(loop, loop);
            Directory.CreateSymbolicLink(Path.Combine(dir, "config"), Path.Combine(dir, "gone-config"));
            var layout = PolicyFixtures.Layout(TargetOsExtensions.Host, AgentCli.Claude);
            var global = PolicyFixtures.Global with
            {
                Filesystem = PolicyFixtures.Global.Filesystem with { Denied = [.. PolicyFixtures.Global.Filesystem.Denied, dangling, loop, under] },
            };
            Assert.Empty(PolicyStore.ThroughSandbox(global, PolicyFixtures.Override, null, layout));

            var db = Path.Combine(dir, "p.db");
            var cs = $"Data Source={db};Pooling=False";
            Yawble.Core.Tests.Bus.TemplateDb.CopyTo(db);
            var store = new PolicyStore(cs, PolicyStore.ThroughSandbox);
            store.SaveGlobal(global, layout);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void ThePolicyDryRunUsesTheWalk_ASampleWithABrokenDotfileLinkCompiles()
    {
        // Any host: the sample run the dry run compiles (PolicyStore.SampleRun) with a broken ~/.ssh and a looping ~/.aws.
        var disk = Linux().Link(Ssh, "/gone/ssh").Link(Home + "/.aws", Home + "/.aws");
        var sample = PolicyStore.SampleRun(PolicyFixtures.Layout(TargetOs.Linux, AgentCli.Claude)) with { DeniedLstat = disk.Lstat };
        var compiled = SandboxRequestCompiler.Compile(PolicyFixtures.Global, PolicyFixtures.Override, null, sample);
        Assert.Empty(disk.Refused(Denied(compiled)));
        Assert.Contains("/gone/ssh", Denied(compiled));
        Assert.DoesNotContain(Home + "/.aws", Denied(compiled));
        Assert.Equal(2, compiled.DeniedChanges.Count);
    }

    // ---- the real disk's lstat

    [Fact]
    public void HostLstat_TellsALinkADanglingLinkARealFolderAndAMissingPathApart()
    {
        var dir = Directory.CreateTempSubdirectory("yawble-943-").FullName;
        try
        {
            var real = Directory.CreateDirectory(Path.Combine(dir, "real")).FullName;
            Assert.Equal(PathEntry.Present, DeniedLinks.HostLstat(real));
            Assert.Equal(PathEntry.Missing, DeniedLinks.HostLstat(Path.Combine(dir, "missing")));
            Assert.Equal(PathEntry.Missing, DeniedLinks.HostLstat(Path.Combine(dir, "missing", "deeper")));
            var gone = Path.Combine(dir, "gone");
            try
            {
                Directory.CreateSymbolicLink(Path.Combine(dir, "dangling"), gone);
                Directory.CreateSymbolicLink(Path.Combine(dir, "valid"), real);
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException)
            {
                Assert.Skip($"this host refuses to make a symbolic link: {e.Message}");
            }
            Assert.Equal(PathEntry.LinkTo(gone), DeniedLinks.HostLstat(Path.Combine(dir, "dangling")));
            Assert.Equal(PathEntry.LinkTo(real), DeniedLinks.HostLstat(Path.Combine(dir, "valid")));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // ---- the launcher's log

    [Fact]
    public async Task TheLauncherLogsEachRewrittenAndLeftOutPath()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the launcher builds a layout for the host's own OS; Windows is never walked");
        var lines = new List<string>();
        string? ssh = null, aws = null;
        await using var kit = await LaunchKit.StartAsync(
            hostWith: (_, host) =>
            {
                ssh = host.Home.TrimEnd('/') + "/.ssh";
                aws = host.Home.TrimEnd('/') + "/.aws";
                return host with
                {
                    Lstat = p => p == ssh ? PathEntry.LinkTo("/nonexistent-943/ssh") : p == aws ? PathEntry.LinkTo(aws) : DeniedLinks.HostLstat(p),
                };
            },
            log: l => { lock (lines) lines.Add(l); });
        kit.Backend.Script = (_, p) => { p.Exit(0); return Task.CompletedTask; };
        await kit.Bus.PersonTellAsync("alpha", "dev1", "hello", ct: Ct);
        await kit.OutcomeAsync("dev1");

        List<string> logged;
        lock (lines) logged = [.. lines];
        Assert.Contains(logged, l => l.EndsWith($": denied path {ssh} is a dangling link: /nonexistent-943/ssh is denied in its place", StringComparison.Ordinal));
        Assert.Contains(logged, l => l.Contains($": denied path {aws} is a link loop", StringComparison.Ordinal) && l.EndsWith("it is left out of the request", StringComparison.Ordinal));

        string json;
        lock (kit.Backend.Requests) json = kit.Backend.Requests.Single().Json;
        var denied = JsonNode.Parse(json)!["filesystem"]!["deniedPaths"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        Assert.Contains("/nonexistent-943/ssh", denied);
        Assert.DoesNotContain(aws, denied);
    }

    // ---- bypass inputs for the refusal

    private static GlobalPolicy Policy(string[] denied, string[]? rw = null, string[]? ro = null) => PolicyFixtures.Global with
    {
        Filesystem = PolicyFixtures.Global.Filesystem with
        {
            Denied = [.. PolicyFixtures.Global.Filesystem.Denied, .. denied],
            Readwrite = rw ?? [],
            Readonly = [.. PolicyFixtures.Global.Filesystem.Readonly, .. ro ?? []],
        },
    };

    /// <summary>
    /// What production does with this policy on this disk: the production pipeline (canonicaliser = realpath of the fake,
    /// as HostPathCanonicalizer; the walk; the invariants). Either "refused: ..." or the request's lists.
    /// </summary>
    private static (bool Refused, string Why, List<string> Denied, List<string> Rw, List<string> Ro) Production(
        GlobalPolicy global, Disk disk, TargetOs os = TargetOs.Linux)
    {
        // The production canonicaliser's walk (a missing tail appended to the real folder reached).
        var Canon = disk.Canonical;
        var run = Run(os, disk);
        try
        {
            var c = SandboxRequestCompiler.Compile(global, null, null, run, Canon);
            var problems = SandboxRequestInvariants.Check(c, run, Canon);
            if (problems.Count > 0) return (true, "invariants: " + string.Join(" | ", problems), [], [], []);
            return (false, "", Denied(c), List(c, "readwritePaths"), List(c, "readonlyPaths"));
        }
        catch (PolicyException e) { return (true, "merger: " + string.Join(" | ", e.Errors), [], [], []); }
        catch (InvalidOperationException e) { return (true, "walk: " + e.Message, [], [], []); }
    }

    /// <summary>Fail closed: refused, or <paramref name="place"/> denied in its real form and not granted.</summary>
    private static void NeverOpen(GlobalPolicy global, Disk disk, string place, TargetOs os = TargetOs.Linux)
    {
        var r = Production(global, disk, os);
        if (r.Refused) return;
        var paths = new PolicyPaths(os, os == TargetOs.MacOS ? MacHome : Home);
        string B(string p) => p.Length > 1 ? p.TrimEnd('/') : p;
        Assert.True(r.Denied.Any(d => paths.Same(B(d), place)),
            $"{place} is not denied; denied=[{string.Join(", ", r.Denied)}]");
        Assert.DoesNotContain(r.Rw.Concat(r.Ro), g => paths.Same(B(g), place));
    }

    [Theory]
    [InlineData("~/src//proj")]
    [InlineData("~/src/./proj")]
    [InlineData("~/src/proj/")]
    [InlineData("~/src/proj//")]
    [InlineData("~/src/proj/.")]
    [InlineData("~/./src/proj")]
    [InlineData("//home/alice/src/proj")]
    [InlineData("/home//alice/src/proj/")]
    [InlineData("~/src/x/../proj")]           // x real
    [InlineData("~/src/gone/../proj")]        // gone missing: realpath fails, the canonicaliser gives it back as written
    [InlineData("~/../alice/src/proj")]
    [InlineData("/../home/alice/src/proj")]
    [InlineData("~/lsrc/../src/proj")]        // .. after a link: lsrc -> src, its parent is the home
    public void ALiteralDenialOfAGrantWrittenNonNormally_NeverSlipsPastBothRules(string denial)
    {
        // The merger's link rule skips a denial whose as-given form equals its canonical form, or equals a grant as given;
        // then the old rule (deny wins, the grant dropped) must catch it. Either way the grant is never left open.
        var disk = Linux().Folder(Home + "/src/x").Link(Home + "/lsrc", "src");
        NeverOpen(Policy([denial], ["~/src/proj"]), disk, Grant);
        // The grant written non-normally too.
        NeverOpen(Policy([denial], ["~/src//proj/"]), disk, Grant);
        NeverOpen(Policy([denial], ["~/lsrc/proj"]), disk, Grant);
        // A read-only grant.
        NeverOpen(Policy([denial], null, ["~/src/proj"]), disk, Grant);
    }

    [Theory]
    [InlineData("~/SRC/proj")]
    [InlineData("~/src/PROJ/")]
    [InlineData("/users/ALICE/src/proj")]
    [InlineData("/USERS/alice/src//Proj/.")]
    public void OnMacOS_ALiteralDenialOfAGrantInAnotherCase_NeverSlipsPastBothRules(string denial)
    {
        var disk = Mac().Folder(MacHome + "/src/proj");
        NeverOpen(Policy([denial], ["~/src/proj"]), disk, MacHome + "/src/proj", TargetOs.MacOS);
        NeverOpen(Policy(["~/src/proj"], [denial]), disk, MacHome + "/src/proj", TargetOs.MacOS);
    }

    [Theory]
    [InlineData("/USERS/alice/src/proj")]
    [InlineData("/Users/Alice/SRC/proj/")]
    [InlineData("../ALICE/src/PROJ")]
    [InlineData("SRC/proj/")]
    public void OnMacOS_AnImplicitSshLinkOntoAGrantInAnotherCase_RefusesTheRun(string target)
    {
        // The fake disk is case-sensitive: the target is "missing", so it is a dangling link to the grant in another case.
        var disk = Mac().Folder(MacHome + "/src/proj").Link(MacHome + "/.ssh", target);
        var r = Production(Policy([], ["~/src/proj"]), disk, TargetOs.MacOS);
        Assert.True(r.Refused, "the run started");
        Assert.Contains(MacHome + "/.ssh", r.Why);
    }

    [Theory]
    [InlineData("~/l/../proj", Home + "/proj", true)]     // reads as the read-only grant ~/proj
    [InlineData("~/l/../proj", Home + "/proj", false)]    // ~/proj not granted (missing): a plain missing path
    [InlineData("~/l/../proj/", Home + "/proj", false)]
    [InlineData("~/l/./../proj", Home + "/proj", false)]
    public void ADotDotAfterALinkInAPolicyDenial_OntoAGrant_RefusesTheRun(string denial, string lexical, bool roGrant)
    {
        // Formerly a finding (".." collapsed by text before the canonicaliser): l -> ~/src/x, so to the OS "~/l/../proj" is ~/src/proj, the
        // read/write grant. The ".." now reaches the canonicaliser, the merger compares the denial as written, and the run
        // is refused naming the denial as written and where it points; the textual ~/proj is never what is decided on.
        var disk = Linux().Folder(Home + "/src/x").Link(Home + "/l", Home + "/src/x");
        if (roGrant) disk.Folder(Home + "/proj");
        Assert.Equal(Grant, disk.RealPath(Home + "/l/../proj"));
        Assert.Equal(Grant, disk.Canonical(Home + "/l/../proj"));
        var r = Production(Policy([denial], ["~/src/proj"], roGrant ? ["~/proj"] : null), disk);
        Assert.True(r.Refused, $"the run started: rw=[{string.Join(", ", r.Rw)}] denied=[{string.Join(", ", r.Denied)}]");
        Assert.Contains(Home + "/l/../proj", r.Why);
        Assert.Contains(Grant, r.Why);
        Assert.DoesNotContain(lexical + "'", r.Why);
        // The walk alone, given the path as written, refuses it too.
        Assert.Throws<DeniedPathRefusedException>(() => DeniedLinks.Apply([Home + "/l/../proj"], disk.Lstat,
            new PolicyPaths(TargetOs.Linux, Home), [(Grant, "a read/write grant")]));
    }

    [Fact]
    public void ADotDotAfterALinkInAPolicyDenial_DeniesTheRealPlaceNotTheTextualOne()
    {
        // The same with no grant involved: "~/l/../secret" is denied where the OS puts it, ~/src/secret, not ~/secret.
        var disk = Linux().Folder(Home + "/src/x").Folder(Home + "/src/secret").Link(Home + "/l", Home + "/src/x");
        var r = Production(Policy(["~/l/../secret"]), disk);
        Assert.False(r.Refused, r.Why);
        Assert.Contains(Home + "/src/secret", r.Denied);
        Assert.DoesNotContain(Home + "/secret", r.Denied);
    }

    // ---- bypass inputs for a ".." after a link (l -> ~/src/x unless said)

    private static Disk DotDotDisk() => Linux().Folder(Home + "/src/x").Folder(Home + "/.local").Folder("/srv/a/b")
        .Link(Home + "/l", Home + "/src/x")
        .Link(Home + "/l2", Home + "/l")                 // two links
        .Link(Home + "/lsrc", "src")                     // a linked parent (relative)
        .Link(Home + "/deep", "/srv/a/b");

    [Theory]
    [InlineData("~/l/../proj", Grant)]
    [InlineData("~/l//../proj", Grant)]
    [InlineData("~/l/.././proj", Grant)]
    [InlineData("~/l/../proj//", Grant)]
    [InlineData("/home/alice/l/../proj", Grant)]
    [InlineData("//home//alice/./l/../proj/.", Grant)]
    [InlineData("~/l2/../proj", Grant)]                  // l2 -> l -> ~/src/x
    [InlineData("~/lsrc/x/../proj", Grant)]              // a linked parent, then a real folder and ..
    [InlineData("~/l/../../src/proj", Grant)]
    [InlineData("~/l/../..", Home)]
    [InlineData("~/l/../../", Home)]
    [InlineData("~/l/../../.local/share/yawble", App)]
    [InlineData("~/deep/../../..", "/")]
    [InlineData("~/deep/../../../", "/")]
    [InlineData("~/l/../../../..", "/")]
    public void ADotDotAfterALinkInAPolicyDenial_OntoAGrantTheHomeTheAppRootOrTheRoot_RefusesTheRun(string denial, string place)
    {
        var disk = DotDotDisk();
        Assert.Equal(place, disk.Canonical(new PolicyPaths(TargetOs.Linux, Home).Expand(denial)!));
        foreach (var (grant, n) in new[] { ("~/src/proj", 0), ("~/src/proj", 1), ("~/lsrc/proj", 0), ("~/lsrc//proj/", 1) })
        {
            var r = Production(n == 0 ? Policy([denial], [grant]) : Policy([denial], null, [grant]), disk);
            Assert.True(r.Refused, $"{denial} with grant {grant}: the run started: rw=[{string.Join(", ", r.Rw)}] ro=[{string.Join(", ", r.Ro)}] denied=[{string.Join(", ", r.Denied)}]");
            Assert.Contains(place, r.Why);
        }
        // A grant written exactly as the denial (same text once tidied): the denial is the place itself, deny wins and the
        // grant is dropped (the old rule), or the run is refused - never open.
        if (place == Grant)
        {
            NeverOpen(Policy([denial], ["~/l/../proj"]), disk, Grant);
            NeverOpen(Policy([denial], [denial]), disk, Grant);
            NeverOpen(Policy([denial], null, [denial]), disk, Grant);
        }
    }

    [Theory]
    [InlineData("~/l/../PROJ")]
    [InlineData("~/l/../Proj/")]
    [InlineData("/Users/alice/l/../pRoJ/.")]
    // (A link written in another case, /USERS/alice/l, is not followed by this case-sensitive fake disk; on APFS it is.)
    public void OnMacOS_ADotDotAfterALinkInAPolicyDenial_OntoAGrantInAnotherCase_NeverOpensIt(string denial)
    {
        var disk = Mac().Folder(MacHome + "/src/proj").Folder(MacHome + "/src/x").Link(MacHome + "/l", MacHome + "/src/x");
        NeverOpen(Policy([denial], ["~/src/proj"]), disk, MacHome + "/src/proj", TargetOs.MacOS);
        NeverOpen(Policy([denial], null, ["~/src/proj"]), disk, MacHome + "/src/proj", TargetOs.MacOS);
    }

    [Theory]
    [InlineData("~/src/x/../proj")]      // x a real folder: no link, deny wins (the grant dropped)
    [InlineData("~/src/gone/../proj")]   // a missing name then ..
    public void ADotDotWithNoLinkOrAfterAMissingName_IsUnchanged_DenyWins(string denial)
    {
        var disk = DotDotDisk();
        var r = Production(Policy([denial], ["~/src/proj"]), disk);
        Assert.False(r.Refused, r.Why);
        Assert.Contains(r.Denied, d => d.TrimEnd('/') == Grant);
        Assert.DoesNotContain(r.Rw.Concat(r.Ro), g => g.TrimEnd('/') == Grant);
    }

    // ---- card 1037: a dangling link then ".." whose text reads as a grant refuses the run

    /// <summary>DotDotDisk plus dangling links: dl -> ~/gone/y (~/gone missing), dlr -> gone/y (relative), dl2 -> dl/z
    /// (two dangling links), dlp -> ~/src/nothere (the target's parent exists, its leaf is missing).</summary>
    private static Disk DanglingDisk() => DotDotDisk()
        .Link(Home + "/dl", Home + "/gone/y")
        .Link(Home + "/dlr", "gone/y")
        .Link(Home + "/dl2", "dl/z")
        .Link(Home + "/dlp", Home + "/src/nothere");

    [Theory]
    [InlineData("~/dl/../src/proj", Home + "/dl/../src/proj", Home + "/gone/src/proj")]
    [InlineData("~/dl/../src/proj/", Home + "/dl/../src/proj", Home + "/gone/src/proj")]            // a trailing slash
    [InlineData("~/dl//../src//proj", Home + "/dl/../src/proj", Home + "/gone/src/proj")]           // //
    [InlineData("~/dl/./../src/./proj", Home + "/dl/../src/proj", Home + "/gone/src/proj")]         // /./
    [InlineData("//home/alice/./dl/../src/proj/.", Home + "/dl/../src/proj", Home + "/gone/src/proj")]
    [InlineData("~/dl2/../src/proj", Home + "/dl2/../src/proj", Home + "/gone/y/src/proj")]        // two dangling links
    [InlineData("~/dlr/../src/proj", Home + "/dlr/../src/proj", Home + "/gone/src/proj")]          // a relative target
    [InlineData("~/dlp/../src/proj", Home + "/dlp/../src/proj", Home + "/src/src/proj")]           // the target's parent exists
    [InlineData("~/dl/../../alice/src/proj", Home + "/dl/../../alice/src/proj", Home + "/alice/src/proj")] // ../..
    [InlineData("~/dl/../src", Home + "/dl/../src", Home + "/gone/src")]                          // a parent of the grant
    [InlineData("~/dl/../src/proj/sub", Home + "/dl/../src/proj/sub", Home + "/gone/src/proj/sub")] // a child of the grant
    public void ADanglingLinkThenDotDot_OntoAGrant_RefusesTheRun(string denial, string written, string wouldLead)
    {
        // Formerly pinned as ADanglingLinkThenDotDot_IsDeniedWhereTheLinkWouldLead_NotAtTheTextualPlace: the canonicaliser
        // took dl first, so "~/dl/../src/proj" was denied at ~/gone/src/proj and ~/src/proj stayed granted. Now, as for a
        // real link (ADotDotAfterALinkInAPolicyDenial_OntoAGrant_RefusesTheRun), the run is refused, naming the denial as
        // written, where the link would lead and the grant.
        var disk = DanglingDisk();
        Assert.Equal(wouldLead, disk.Canonical(written));
        foreach (var readOnly in new[] { false, true })
        {
            var r = Production(readOnly ? Policy([denial], null, ["~/src/proj"]) : Policy([denial], ["~/src/proj"]), disk);
            Assert.True(r.Refused, $"{denial} (ro {readOnly}): the run started: rw=[{string.Join(", ", r.Rw)}] ro=[{string.Join(", ", r.Ro)}] denied=[{string.Join(", ", r.Denied)}]");
            Assert.StartsWith("merger: ", r.Why);
            Assert.Contains($"'{written}'", r.Why);
            Assert.Contains($"'{wouldLead}'", r.Why);
            Assert.Contains($"'{Grant}'", r.Why);
        }
        // The walk alone, given the path as written, refuses it too.
        var e = Assert.Throws<DeniedPathRefusedException>(() => DeniedLinks.Apply([written], disk.Lstat,
            new PolicyPaths(TargetOs.Linux, Home), [(Grant, "a read/write grant")]));
        var why = Assert.Single(e.Reasons);
        Assert.Contains(written, why);
        Assert.Contains(wouldLead, why);
        Assert.Contains(Grant + " (a read/write grant)", why);
        Assert.Null(DeniedLinks.Check(written, disk.Lstat).Emitted);
        Assert.Equal((Lexical: written, wouldLead), (Lexical: written, DeniedLinks.DanglingThenDotDot(written, disk.Lstat)!.Value.WouldLead));
    }

    [Theory]
    [InlineData("~/dl/../src/proj", "~/dl/../src/proj")]    // the grant itself written through the dangling link
    [InlineData("~/dl/../src/proj", "~/src//proj/")]         // the grant written non-normally
    [InlineData("~/dl/../src/proj", "~/lsrc/proj")]          // the grant through a valid link
    [InlineData("~/dl/../..", "~/src/proj")]                 // the text is /home, a parent of the home
    [InlineData("~/dl/../../..", "~/src/proj")]              // the text is /
    [InlineData("~/dl/../../alice", "~/src/proj")]           // the text is the home
    [InlineData("~/dl/../.local", "~/src/proj")]             // the text is a parent of the app root
    public void ADanglingLinkThenDotDot_OntoAGrantWrittenOtherwiseTheHomeTheAppRootOrTheRoot_RefusesTheRun(string denial, string grant)
    {
        var disk = DanglingDisk();
        var r = Production(Policy([denial], [grant]), disk);
        Assert.True(r.Refused, $"{denial} with grant {grant}: the run started: rw=[{string.Join(", ", r.Rw)}] denied=[{string.Join(", ", r.Denied)}]");
        Assert.Contains("dangling link and then '..'", r.Why);
    }

    [Theory]
    [InlineData("~/dl/../SRC/proj")]
    [InlineData("~/dl/../src/PROJ/")]
    [InlineData("/Users/alice/dl/../Src/proj/sub")]
    [InlineData("~/dl/../SRC")]
    public void OnMacOS_ADanglingLinkThenDotDot_OntoAGrantInAnotherCase_RefusesTheRun(string denial)
    {
        var disk = Mac().Folder(MacHome + "/src/proj").Link(MacHome + "/dl", MacHome + "/gone/y");
        foreach (var readOnly in new[] { false, true })
        {
            var r = Production(readOnly ? Policy([denial], null, ["~/src/proj"]) : Policy([denial], ["~/src/proj"]), disk, TargetOs.MacOS);
            Assert.True(r.Refused, $"{denial} (ro {readOnly}): the run started: denied=[{string.Join(", ", r.Denied)}]");
            Assert.Contains(MacHome + "/gone/", r.Why);
            Assert.Contains($"'{MacHome}/src/proj'", r.Why);
        }
    }

    [Theory]
    [InlineData("~/dl/../secret", Home + "/gone/secret")]          // no grant at or around the textual place
    [InlineData("~/dl/../src/other", Home + "/gone/src/other")]    // a sibling of the grant
    [InlineData("~/dlp/../secret/", Home + "/src/secret")]
    public void ADanglingLinkThenDotDot_WithNoGrantAtTheTextualPlace_IsDeniedWhereTheLinkWouldLead_AndTheRunStarts(string denial, string wouldLead)
    {
        // The allowed call: the same walk, no grant overlap - denied where the link would lead, the grant kept.
        var disk = DanglingDisk();
        var r = Production(Policy([denial], ["~/src/proj"]), disk);
        Assert.False(r.Refused, r.Why);
        Assert.Contains(wouldLead, r.Denied);
        Assert.Contains(Grant, r.Rw);
        // The walk alone does not refuse it either (it is left out: the OS stops at the missing name).
        var written = new PolicyPaths(TargetOs.Linux, Home).Expand(denial)!;
        var (list, changes) = DeniedLinks.Apply([written], disk.Lstat, new PolicyPaths(TargetOs.Linux, Home), [(Grant, "a read/write grant")]);
        Assert.Empty(list);
        Assert.Contains("a missing folder followed by ..", Assert.Single(changes).Why);
    }

    [Theory]
    [InlineData("~/src/x/../proj")]      // x a real folder
    [InlineData("~/src/gone/../proj")]   // a missing name (not a link) then ..
    [InlineData("~/l/../proj")]          // a valid link then .. (refused by the real-link rule, not this one)
    [InlineData("~/l/gone/../../proj")]  // a valid link, then a missing name then ..
    [InlineData("~/dl")]                 // a dangling link with no .. after it
    public void NotADanglingLinkThenDotDot_IsNotThisRule(string denial)
    {
        var disk = DanglingDisk();
        Assert.Null(DeniedLinks.DanglingThenDotDot(new PolicyPaths(TargetOs.Linux, Home).Expand(denial)!, disk.Lstat));
        var r = Production(Policy([denial], ["~/src/proj"]), disk);
        Assert.DoesNotContain("dangling link and then '..'", r.Why);
    }

    [Fact]
    public void OnWindows_TheMergerNeverLooksAtTheDisk()
    {
        var asked = new List<string>();
        var layout = PolicyFixtures.Run(TargetOs.Windows, CredentialMode.ClaudeSubscription).Layout;
        var global = Policy([@"C:\Users\alice\dl\..\src\proj"], [@"C:\Users\alice\src\proj"]);
        var merged = PolicyMerger.Merge(global, null, null, layout, deniedLstat: p => { asked.Add(p); return PathEntry.LinkTo(@"C:\gone\y"); });
        Assert.Empty(asked);
        Assert.Equal(PolicyMerger.Merge(global, null, null, layout).Violations, merged.Violations);
    }

    /// <summary>Grants written with ".." after a link whose real place is excluded, and the same place written plainly.</summary>
    public static TheoryData<string, string> ExcludedGrants => new()
    {
        { "~/l/../..", "~" },
        { "~/l/../../", "~" },
        { "~/l2/../..", "~" },
        { "~/l/../../.local/share/yawble", "~/.local/share/yawble" },
        { "~/l/../../.local", "~/.local" },
        { "~/l/../../.local/share", "~/.local/share" },
        { "~/deep/../../..", "/" },
        { "~/l/../../..", "/home" },
        { "~/l/../../.ssh", "~/.ssh" },
        { "~/l/../../.claude", "~/.claude" },
        { "~/l/../../.nvm", "~/.nvm" },
        { "~/l/../../.local/share/yawble/teams", "~/.local/share/yawble/teams" },
    };

    private static readonly string[] AlwaysRefusedReal = ["~", "~/.local/share/yawble", "~/.local", "~/.local/share", "/", "/home",
        "~/.ssh", "~/.claude", "~/.local/share/yawble/teams"];

    private static Disk ExcludedDisk() =>
        DotDotDisk().Folder(Home + "/.ssh").Folder(Home + "/.claude").Folder(Home + "/.nvm").Folder(App + "/teams");

    [Theory]
    [MemberData(nameof(ExcludedGrants))]
    public void APolicyGrantWithADotDotAfterALink_IsTreatedAsItsRealPlace_AndAnExcludedOneIsRefused(string dotted, string literal)
    {
        var disk = ExcludedDisk();
        var paths = new PolicyPaths(TargetOs.Linux, Home, disk.Canonical);
        Assert.Equal(paths.Resolve(literal), paths.Resolve(dotted));
        foreach (var (rw, ro) in new[] { ((string[]?)[dotted], (string[]?)null), (null, [dotted]) })
        {
            var r = Production(Policy([], rw, ro), disk);
            var plain = Production(Policy([], rw is null ? null : [literal], ro is null ? null : [literal]), disk);
            Assert.Equal(plain.Refused, r.Refused);
            Assert.Equal(plain.Rw.Order(), r.Rw.Order());
            Assert.Equal(plain.Ro.Order(), r.Ro.Order());
            if (AlwaysRefusedReal.Contains(literal))
            {
                var real = paths.Resolve(literal)!;
                Assert.True(r.Refused || !r.Rw.Concat(r.Ro).Any(g => paths.Same(g.Length > 1 ? g.TrimEnd('/') : g, real)),
                    $"{dotted} granted as {real}: rw=[{string.Join(", ", r.Rw)}] ro=[{string.Join(", ", r.Ro)}]");
            }
        }
    }

    [Theory]
    [MemberData(nameof(ExcludedGrants))]
    public void ATeamFolderWithADotDotAfterALink_IsTreatedAsItsRealPlace_AndAnExcludedOneIsDropped(string dotted, string literal)
    {
        var disk = ExcludedDisk();
        var layout = PolicyFixtures.Layout(TargetOs.Linux, AgentCli.Claude);
        var paths = new PolicyPaths(TargetOs.Linux, Home, disk.Canonical);
        var global = Policy([]);
        foreach (var write in new[] { true, false })
        {
            var m = PolicyMerger.Merge(global, null, null, layout, disk.Canonical, teamFolders: [new TeamFolderGrant(dotted, write)]);
            var plain = PolicyMerger.Merge(global, null, null, layout, disk.Canonical, teamFolders: [new TeamFolderGrant(literal, write)]);
            Assert.Equal(plain.Violations.Count, m.Violations.Count);
            Assert.Equal(plain.Policy.Readwrite.Order(), m.Policy.Readwrite.Order());
            Assert.Equal(plain.Policy.Readonly.Order(), m.Policy.Readonly.Order());
            if (AlwaysRefusedReal.Contains(literal))
            {
                var real = paths.Resolve(literal)!;
                Assert.False(m.Violations.Count == 0 && m.Policy.Readwrite.Concat(m.Policy.Readonly).Any(g => paths.Same(g, real)),
                    $"team folder {dotted} granted as {real}");
            }
        }
        // What the team's folder list refuses when it is written (the ask rules), as for the place written plainly.
        Assert.Equal(FolderAskRules.Problem(paths, paths.Resolve(literal)!, FolderAccess.ReadWrite, layout, global, []),
            FolderAskRules.Problem(paths, paths.Resolve(dotted)!, FolderAccess.ReadWrite, layout, global, []));
    }

    [Theory]
    [MemberData(nameof(ExcludedGrants))]
    public void AFolderAskWithADotDotAfterALink_IsRefusedWhenItsRealPlaceIsExcluded(string dotted, string literal)
    {
        var disk = ExcludedDisk();
        var layout = PolicyFixtures.Layout(TargetOs.Linux, AgentCli.Claude);
        var paths = new PolicyPaths(TargetOs.Linux, Home, disk.Canonical);
        var resolved = paths.Resolve(Home + dotted[1..])!;   // an ask gives an absolute path
        Assert.Equal(paths.Resolve(literal), resolved);
        foreach (var access in new[] { FolderAccess.Read, FolderAccess.ReadWrite })
        {
            var problem = FolderAskRules.Problem(paths, resolved, access, layout, Policy([]), []);
            if (AlwaysRefusedReal.Contains(literal)) Assert.NotNull(problem);
            Assert.Equal(FolderAskRules.Problem(paths, paths.Resolve(literal)!, access, layout, Policy([]), []), problem);
        }
    }

    [Fact]
    public void AGrantWrittenWithADotDotAfterALink_IsGrantedAtItsRealPlace_NotTheTextualOne()
    {
        // ~/l/../proj is ~/src/proj: granted there, never ~/proj.
        var disk = DotDotDisk().Folder(Home + "/proj");
        var r = Production(Policy([], ["~/l/../proj"]), disk);
        Assert.False(r.Refused, r.Why);
        Assert.Contains(Grant, r.Rw);
        Assert.DoesNotContain(Home + "/proj", r.Rw.Concat(r.Ro));
    }

    [Theory]
    [InlineData("src", Home + "/src")]                 // the parent of a grant
    [InlineData("/home", "/home")]                     // the home's parent
    [InlineData("..", "/home")]
    [InlineData("../../", "/")]
    public void AValidDenialLinkOntoAParentOfAGrantOrOfTheHome_NeverOpensIt(string target, string place)
    {
        var disk = Linux().Link(Ssh, target);
        var r = Production(Policy([], ["~/src/proj"]), disk);
        if (place == "/") { Assert.True(r.Refused); Assert.Contains(Ssh, r.Why); return; }
        if (!r.Refused) Assert.Contains(r.Denied, d => d.TrimEnd('/') == place); // denied (deny wins: closed)
        // The walk alone (no canonicaliser) never drops it either.
        var walked = DeniedLinks.Apply([Ssh], disk.Lstat, new PolicyPaths(TargetOs.Linux, Home), [(Grant, "a read/write grant")]);
        Assert.Equal([Ssh], walked.Denied);
    }

    [Theory]
    [InlineData("src/new", false)]
    [InlineData("./src/../src/new/", false)]
    [InlineData("src/proj", true)]
    [InlineData("../alice/src/proj/.", true)]
    public void ARelativeLinkTargetOntoAGrant_RefusesTheRun(string target, bool valid)
    {
        var disk = Linux().Link(Ssh, target);
        var grant = valid ? "~/src/proj" : "~/src/new";
        var place = valid ? Grant : Home + "/src/new";
        // Through the production canonicaliser and through the walk alone.
        var r = Production(Policy([], [grant]), disk);
        Assert.True(r.Refused, "the run started");
        Assert.Contains(Ssh, r.Why);
        Assert.Contains(place, r.Why);
        var e = Assert.Throws<DeniedPathRefusedException>(() => Compile(TargetOs.Linux, disk, WithGrant(grant)));
        Assert.StartsWith($"denied path {Ssh} {(valid ? "is a link to" : "is a dangling link onto")} {place} (a read/write grant)", Assert.Single(e.Reasons));
    }

    [Theory]
    [InlineData(TargetOs.Linux, "/.ssh")]
    [InlineData(TargetOs.Linux, "/.claude")]
    [InlineData(TargetOs.MacOS, "/.ssh")]
    [InlineData(TargetOs.MacOS, "/.claude")]
    public void ALinkChainEndingDanglingAtAGrant_RefusesTheRun(TargetOs os, string name)
    {
        var home = os == TargetOs.MacOS ? MacHome : Home;
        var disk = (os == TargetOs.MacOS ? Mac() : Linux()).Folder(home + "/src").Folder("/opt")
            .Link(home + name, "/opt/a").Link("/opt/a", "b/").Link("/opt/b", "../" + home.TrimStart('/') + "/src/./new");
        // ~/.ssh a policy denial on Linux (Global), implicit on macOS; ~/.claude implicit on both.
        var r = Production(Policy(["~/.ssh"], ["~/src/new"]), disk, os);
        Assert.True(r.Refused, "the run started");
        Assert.Contains(home + name, r.Why);
        Assert.Contains(home + "/src/new", r.Why);
    }

    [Fact]
    public void ADenialThatIsAGrantsLinkedParent_NeverOpensTheGrantsPlace()
    {
        var disk = Linux().Link(Home + "/lsrc", "src");
        // The denial is the linked parent of the grant: denied at its real place (a parent of the grant: closed).
        var parent = Production(Policy(["~/lsrc"], ["~/lsrc/proj"]), disk);
        if (!parent.Refused) Assert.Contains(Home + "/src", parent.Denied);
        // The denial through the linked parent onto the grant written plainly: refused by the link rule.
        var through = Production(Policy(["~/lsrc/proj"], ["~/src/proj"]), disk);
        Assert.True(through.Refused, "the run started");
        Assert.Contains("~/lsrc/proj".Replace("~", Home), through.Why);
        // The plain denial with the grant through the linked parent: deny wins, the grant dropped (or refused).
        NeverOpen(Policy(["~/src/proj"], ["~/lsrc/proj"]), disk, Grant);
        // Both through the same linked parent: the same denial as given, deny wins.
        NeverOpen(Policy(["~/lsrc/proj"], ["~/lsrc/proj"]), disk, Grant);
        // Through two different links to the same grant: refused (not the same given form).
        var two = Production(Policy(["~/lsrc2/proj"], ["~/lsrc/proj"]), disk.Link(Home + "/lsrc2", Home + "/lsrc"));
        Assert.True(two.Refused, "the run started");
    }

    [Theory]
    [InlineData("/")]
    [InlineData("//")]
    [InlineData(Home)]
    [InlineData(Home + "/")]
    [InlineData("/home//alice")]
    [InlineData("/home/alice/.")]
    [InlineData(App)]
    [InlineData(App + "/")]
    [InlineData(Grant)]
    [InlineData(Grant + "/")]
    [InlineData("/home/alice/src/../src/proj")]
    public void AForgedRequestDenyingTheRootTheHomeTheAppRootOrAGrant_IsRefusedByTheInvariants(string forged)
    {
        var run = Run(TargetOs.Linux, Linux());
        var compiled = Compile(TargetOs.Linux, Linux(), WithGrant("~/src/proj"));
        Assert.Empty(SandboxRequestInvariants.Check(compiled, run));
        var request = (JsonObject)compiled.Request.DeepClone();
        request["filesystem"]!["deniedPaths"]!.AsArray().Add(forged);
        Assert.NotEmpty(SandboxRequestInvariants.CheckRequest(request, run));
    }

    [Theory]
    [InlineData(MacHome)]
    [InlineData("/users/ALICE/")]
    [InlineData("/")]
    [InlineData(MacHome + "/Library/Application Support/Yawble")]
    [InlineData("/USERS/alice/library/application support/yawble")]
    public void OnMacOS_AForgedDeniedHomeOrAppRootInAnyCase_IsRefusedByTheInvariants(string forged)
    {
        var (compiled, run) = Plain(TargetOs.MacOS);
        var request = (JsonObject)compiled.Request.DeepClone();
        request["filesystem"]!["deniedPaths"]!.AsArray().Add(forged);
        Assert.Contains(SandboxRequestInvariants.CheckRequest(request, run), p => p.Contains("is never denied"));
    }

    [Fact]
    public void ThePolicyDryRun_ReturnsTheRefusalReason_OnLinuxAndMacOS()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the dry run walks the real disk only for a Linux or macOS layout on its own host");
        var dir = HostPathCanonicalizer.Canonicalize(Directory.CreateTempSubdirectory("yawble-991-").FullName);
        try
        {
            var grant = Path.Combine(dir, "proj");
            Directory.CreateDirectory(grant);
            var dangling = Path.Combine(dir, "dangling");
            var valid = Path.Combine(dir, "valid");
            File.CreateSymbolicLink(dangling, Path.Combine(dir, "newgrant"));
            Directory.CreateSymbolicLink(valid, grant);
            var layout = PolicyFixtures.Layout(TargetOsExtensions.Host, AgentCli.Claude);
            var global = Policy([dangling], [Path.Combine(dir, "newgrant")]);
            var reasons = PolicyStore.ThroughSandbox(global, PolicyFixtures.Override, null, layout);
            Assert.Contains(reasons, r => r.Contains(dangling) && r.Contains(Path.Combine(dir, "newgrant")));
            var reasons2 = PolicyStore.ThroughSandbox(Policy([valid], [grant]), PolicyFixtures.Override, null, layout);
            Assert.Contains(reasons2, r => r.Contains(valid) && r.Contains(grant));

            var cs = $"Data Source={Path.Combine(dir, "p.db")};Pooling=False";
            Yawble.Core.Tests.Bus.TemplateDb.CopyTo(Path.Combine(dir, "p.db"));
            Assert.ThrowsAny<Exception>(() => new PolicyStore(cs, PolicyStore.ThroughSandbox).SaveGlobal(global, layout));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void ThePolicyDryRun_CatchesTheWalksRefusal()
    {
        // Any host: ThroughSandbox's catch for DeniedPathRefusedException returns its reasons (as a sample compile shows them).
        var disk = Linux().Folder(Home + "/src").Link(Ssh, Home + "/src/new");
        var sample = PolicyStore.SampleRun(PolicyFixtures.Layout(TargetOs.Linux, AgentCli.Claude)) with { DeniedLstat = disk.Lstat };
        var e = Assert.Throws<DeniedPathRefusedException>(() => SandboxRequestCompiler.Compile(WithGrant("~/src/new"), PolicyFixtures.Override, null, sample));
        Assert.Contains(e.Reasons, r => r.Contains(Ssh) && r.Contains(Home + "/src/new"));
    }
}
