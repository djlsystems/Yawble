using System.Text.Json.Nodes;
using Yawble.Core.Agents;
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
    [InlineData("gone/../vault", Home + "/vault")]             // .. after a missing name: taken lexically, then walked again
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
    public void Finding_ADotAfterTheMissingNameIsEmittedUnnormalized(string target, string normalized)
    {
        // FINDING: a "." that follows the first missing name stays in the emitted path ("/home/alice/gone/./x"): the
        // missing names are joined as written, only ".." is collapsed. The sandbox gets a deny entry that is not
        // normalized; Seatbelt matches literal paths, so such an entry may never match the place it should deny.
        // Production canonicalises the given path first (HostPathCanonicalizer), which hides most such inputs.
        var disk = Linux().Link(Ssh, target);
        var (emitted, why) = DeniedLinks.Check(Ssh, disk.Lstat);
        Assert.Equal("a dangling link", why);
        Assert.NotEqual(normalized, emitted);
        Assert.Contains("/.", emitted);
        Assert.Equal(normalized, new PolicyPaths(TargetOs.Linux, Home).Normalize(emitted!));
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
        Assert.Equal((Ssh + "//", (string?)null), DeniedLinks.Check(Ssh + "//", disk.Lstat));
        var (denied, changes) = DeniedLinks.Apply([Ssh + "/", "/etc/x/"], disk.Lstat, new PolicyPaths(TargetOs.Linux, Home));
        Assert.Equal([Ssh + "/", "/etc/x/"], denied);
        Assert.Empty(changes);
    }

    [Fact]
    public void Finding_ATrailingSlashOnARewrittenPathIsStripped_ButTheCompilerNormalizesEveryPathBeforeTheWalk()
    {
        // FINDING (minor): DeniedLinks.Check drops the trailing slash of a rewritten path ("~/.ssh/" -> "/vault/ssh").
        // The card asked for it never to be stripped. It cannot reach a request: the compiler's PolicyPaths.Resolve
        // normalises every denied path (slash removed) before the walk, and denying the would-be target without the
        // slash covers a file and a folder alike, so nothing loses its denial.
        var disk = Linux().Folder("/vault").Link(Ssh, "/vault/ssh");
        Assert.Equal(("/vault/ssh", "a dangling link"), DeniedLinks.Check(Ssh + "/", disk.Lstat));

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
    public void ADanglingPolicyDenialWhoseTargetEqualsAGrant_StaysDenied_TheGrantIsNotDropped()
    {
        // The merger drops a grant equal to a given denial; the rewrite comes after it, so here the request carries the
        // same path read/write AND denied. The sandbox's order (deny > read-only > read/write) keeps it closed.
        var disk = Linux().Folder(Home + "/src").Link(Ssh, Home + "/src/new");
        var compiled = Compile(TargetOs.Linux, disk, WithGrant("~/src/new"));
        Assert.Contains(Home + "/src/new", Denied(compiled));
        Assert.Contains(Home + "/src/new", List(compiled, "readwritePaths"));
    }

    [Theory]
    [InlineData("/src/proj/claude")]  // inside a read/write grant
    [InlineData("/src/new")]          // the grant itself
    public void ADanglingImplicitDenialWhoseTargetOverlapsAGrant_RefusesTheRun(string target)
    {
        var disk = Linux().Folder(Home + "/src").Link(Home + "/.claude", Home + target);
        var global = WithGrant(target == "/src/new" ? "~/src/new" : "~/src/proj");
        var e = Assert.Throws<InvalidOperationException>(() => Compile(TargetOs.Linux, disk, global));
        Assert.Contains("overlaps", e.Message);
        Assert.Contains(Home + target, e.Message);
        // Without the link the same policy compiles: the refusal is the rewrite's.
        Compile(TargetOs.Linux, Linux().Folder(Home + "/src"), global);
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
    public void Finding_ADanglingLinkWhoseTargetClimbsBackToARealFolder_IsKeptAsGivenAndTheSandboxRefusesIt(string target, string lexical)
    {
        // Safe: nothing is ever emitted as /, the home, the app root or a grant. But FINDING: the walk collapses
        // "gone/.." lexically, reaches a real folder and returns the given path, which is still a dangling link to the
        // OS (gone is missing, so realpath fails). Sandbox 1.1.0 refuses that request: the run is stopped, the very
        // failure the walk exists to remove. The rule asks for the would-be target or, if none, for the path to be left out.
        var disk = Linux().Link(Ssh, target);
        Assert.Equal(Disk.Outcome.Missing, disk.Walk(Ssh).Outcome);
        Assert.Equal(lexical, new PolicyPaths(TargetOs.Linux, Home).Normalize((target.StartsWith('/') ? "" : Home + "/") + target));
        Assert.Equal((Ssh, (string?)null), DeniedLinks.Check(Ssh, disk.Lstat));

        var compiled = Compile(TargetOs.Linux, disk, WithGrant("~/src/proj"));
        Assert.Empty(compiled.DeniedChanges);
        Assert.DoesNotContain(Denied(compiled), d => d is "/" or "/home" or Home or App || d == Home + "/src/proj");
        Assert.Equal([Ssh], disk.Refused(Denied(compiled)));
    }

    [Fact]
    public void Finding_ADanglingTargetThatClimbsAboveTheRoot_IsLeftOutThoughItIsNoLoop()
    {
        // FINDING (minor): the OS takes ".." at / as / (realpath gives /x once "gone" appears), but the walk leaves the
        // path out ("climbs above the root"). The rule is that only a loop (or an unreadable link) loses its denial;
        // the would-be target here is /x. It is never emitted as / either way.
        var disk = Linux().Link(Ssh, "gone/../../../../x");
        disk.Folder(Home + "/gone").Folder("/x");
        Assert.Equal("/x", disk.RealPath(Ssh));
        disk.Present.Remove(Home + "/gone");
        var (emitted, why) = DeniedLinks.Check(Ssh, disk.Lstat);
        Assert.Null(emitted);
        Assert.Contains("climbs above the root", why);
        var compiled = Compile(TargetOs.Linux, disk);
        Assert.DoesNotContain(Ssh, Denied(compiled));
        Assert.DoesNotContain("/x", Denied(compiled));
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
            SchemaMigrator.Migrate(cs);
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
}
