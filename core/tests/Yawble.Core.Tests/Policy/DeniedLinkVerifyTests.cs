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
    public void ADanglingPolicyDenialWhoseTargetEqualsAGrant_IsLeftOut_TheGrantIsKept()
    {
        // Changed by the fix: on 1da2ed7f the request carried the path denied AND read/write (deny won, closed). Now the
        // rewrite onto a grant is dropped and logged, as the card asked ("never emit a grant"): the grant stays usable,
        // and the place ~/.ssh points at (missing today) is writable by the run.
        var disk = Linux().Folder(Home + "/src").Link(Ssh, Home + "/src/new");
        var compiled = Compile(TargetOs.Linux, disk, WithGrant("~/src/new"));
        Assert.DoesNotContain(Home + "/src/new", Denied(compiled));
        Assert.DoesNotContain(Ssh, Denied(compiled));
        Assert.Contains(Home + "/src/new", List(compiled, "readwritePaths"));
        var change = Assert.Single(compiled.DeniedChanges);
        Assert.Equal($"denied path {Ssh} is a dangling link whose would-be form {Home}/src/new is never denied (the root, the home, the app root or a grant): it is left out of the request", change.Describe());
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
    public void Finding_ADanglingImplicitDenialWhoseTargetEqualsAGrant_IsLeftOutAndTheRunStarts(TargetOs os, string name)
    {
        // FINDING (regression of fail-closed): on 1da2ed7f this run was refused ("grant ... overlaps ... the implicitly
        // denied ...'s target"). Now Apply's never list drops the rewrite (it equals a read/write grant), the change has
        // no emitted form, so the invariants' overlap check for an implicit denial's target is skipped: the run starts
        // with the CLI's host config (or macOS ~/.ssh) not denied in any form, and its would-be place read/write. The
        // run can create it and write e.g. ~/.claude/settings.json (hooks the host CLI runs outside the sandbox) or
        // ~/.ssh/authorized_keys through the link. A loop may leave an implicit denial out; a rewrite onto a grant
        // should still refuse the run (as ~/Library/Keychains does).
        var home = os == TargetOs.MacOS ? MacHome : Home;
        var disk = (os == TargetOs.MacOS ? Mac() : Linux()).Folder(home + "/src").Link(home + name.TrimEnd('/'), home + "/src/new" + (name.EndsWith('/') ? "/" : ""));
        var global = WithGrant("~/src/new");
        var compiled = Compile(os, disk, global);
        Assert.DoesNotContain(home + name.TrimEnd('/'), Denied(compiled));
        Assert.DoesNotContain(home + "/src/new", Denied(compiled));
        Assert.Contains(home + "/src/new", List(compiled, "readwritePaths"));
        Assert.Null(Assert.Single(compiled.DeniedChanges).Emitted);
        Assert.Empty(SandboxRequestInvariants.Check(compiled, Run(os, disk)));
        // Once the run creates it, the implicitly denied path is the granted folder.
        disk.Folder(home + "/src/new");
        Assert.Equal(home + "/src/new", disk.RealPath(home + name.TrimEnd('/')));
    }

    [Fact]
    public void Finding_TheAppsCredentialFolderDanglingOntoAGrant_IsLeftOutAndTheRunStarts()
    {
        // The same for the app's own credential folder (an implicit denial): left out, the run starts.
        var credentials = Run(TargetOs.Linux, null).Layout.CredentialDir;
        var disk = Linux().Folder(Home + "/src").Link(credentials, Home + "/src/new");
        var compiled = Compile(TargetOs.Linux, disk, WithGrant("~/src/new"));
        Assert.DoesNotContain(credentials, Denied(compiled));
        Assert.Contains(Home + "/src/new", List(compiled, "readwritePaths"));
        Assert.Equal(credentials, Assert.Single(compiled.DeniedChanges).Given);
    }

    [Fact]
    public void MacKeychainsDanglingOntoAGrant_StillRefusesTheRun()
    {
        var disk = Mac().Link(Keychains, MacHome + "/src/new");
        var e = Assert.Throws<InvalidOperationException>(() => Compile(TargetOs.MacOS, disk, WithGrant("~/src/new")));
        Assert.Contains("Keychains", e.Message);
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
    public void ANonNormalGivenPathLandingOnTheHomeTheAppRootOrAGrant_IsDroppedAndLogged(string given, string landing)
    {
        var disk = Linked();
        var (emitted, why) = DeniedLinks.Check(given, disk.Lstat);
        Assert.Equal(landing, emitted!.Length > 1 ? emitted.TrimEnd('/') : emitted);
        Assert.Equal("a path not in normal form", why);

        var (list, changes) = DeniedLinks.Apply([given, "/etc/shadow"], disk.Lstat, new PolicyPaths(TargetOs.Linux, Home), Never);
        Assert.Equal(["/etc/shadow"], list);
        var change = Assert.Single(changes);
        Assert.Equal(given, change.Given);
        Assert.Null(change.Emitted);
        Assert.Contains("is never denied (the root, the home, the app root or a grant)", change.Why);
        Assert.EndsWith("it is left out of the request", change.Describe());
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
    [InlineData(Home + "/lroot/../..")]
    public void ANonNormalGivenPathResolvingToTheRoot_IsLeftOut(string given)
    {
        var disk = Linked();
        var (list, changes) = DeniedLinks.Apply([given], disk.Lstat, new PolicyPaths(TargetOs.Linux, Home), Never);
        Assert.Empty(list);
        var change = Assert.Single(changes);
        Assert.Null(change.Emitted);
        Assert.DoesNotContain("climbs", change.Why);
    }

    [Theory]
    [InlineData("/l/", Home + "/")]
    [InlineData("/l", Home)]
    [InlineData("/lapp", App)]
    [InlineData("/lapp/", App + "/")]
    [InlineData("/lgrant/", Grant + "/")]
    [InlineData("/lgrant", Grant)]
    [InlineData("/lnest/", Home + "/")]
    public void ADanglingLinkLandingOnTheHomeTheAppRootOrAGrant_IsDroppedAndLogged(string given, string wouldBe)
    {
        // Only possible while that place is missing on the disk (a dangling link's target is missing): here /home is
        // real but alice is not.
        var disk = new Disk().Folder("/home/bob").Link("/l", "/home/alice/").Link("/lapp", "//home/alice/./.local/share/yawble")
            .Link("/lgrant", "home/alice/src/proj").Link("/lnest", "/l");
        Assert.Equal((wouldBe, "a dangling link"), DeniedLinks.Check(given, disk.Lstat));
        var (list, changes) = DeniedLinks.Apply([given], disk.Lstat, new PolicyPaths(TargetOs.Linux, Home), Never);
        Assert.Empty(list);
        var change = Assert.Single(changes);
        Assert.Null(change.Emitted);
        Assert.StartsWith("a dangling link whose would-be form", change.Why);
        // The never list is given in a non-normal spelling: still caught for the home (PolicyPaths normalises it),
        // and only a trailing slash is forgiven on the rest.
        var spelled = DeniedLinks.Apply([given], disk.Lstat, new PolicyPaths(TargetOs.Linux, Home + "/"), [App + "/", Grant + "/"]);
        Assert.Empty(spelled.Denied);
    }

    [Theory]
    [InlineData(Home)]
    [InlineData("/")]
    [InlineData(App)]
    [InlineData(Grant)]
    public void Finding_AValidLinkToTheHomeTheRootTheAppRootOrAGrant_ThroughTheProductionCanonicaliser_IsDeniedAsThatPlace(string target)
    {
        // FINDING (not from the fix: the never list and the new invariant only look at a REWRITE). Production resolves
        // each path (HostPathCanonicalizer) before the walk, so a VALID ~/.ssh link to the home reaches the walk as the
        // home itself and is kept with no change; the compiler and the invariants accept it, and the request denies /,
        // the home, the app root or the grant. Deny wins in the sandbox: the run is shut out of its own home/clone
        // (fail closed) or a grant is lost. Nothing denied becomes readable.
        var disk = Linux().Link(Ssh, target);
        string Canon(string p) => disk.RealPath(p) ?? p;
        var compiled = SandboxRequestCompiler.Compile(WithGrant("~/src/proj"), null, null, Run(TargetOs.Linux, disk), Canon);
        Assert.Contains(target, Denied(compiled));
        Assert.Empty(compiled.DeniedChanges);
        Assert.DoesNotContain(SandboxRequestInvariants.Check(compiled, Run(TargetOs.Linux, disk), Canon), p => p.Contains("never denied"));
    }

    [Fact]
    public void OnMacOS_TheNeverListIgnoresCase()
    {
        var disk = Mac().Link("/l", "/users/ALICE").Link("/k", "/USERS/alice/library/application support/yawble");
        var paths = new PolicyPaths(TargetOs.MacOS, MacHome);
        var (list, changes) = DeniedLinks.Apply(["/l", "/k/", MacHome + "/Library/."], disk.Lstat, paths,
            [MacHome, MacHome + "/Library/Application Support/Yawble"]);
        Assert.Equal([MacHome + "/Library"], list);
        Assert.Equal(3, changes.Count);
        Assert.All(changes.Take(2), c => Assert.Null(c.Emitted));
    }

    [Fact]
    public void TheCompilerFillsTheNeverListWithTheHomeTheAppRootAndEveryGrant()
    {
        // A dangling ~/.ssh whose would-be target is a (missing) read/write grant: dropped and logged, the grant kept.
        var disk = Linux().Folder(Home + "/src").Link(Ssh, Home + "/src/new/");
        var compiled = Compile(TargetOs.Linux, disk, WithGrant("~/src/new"));
        Assert.DoesNotContain(Denied(compiled), d => d.TrimEnd('/') == Home + "/src/new");
        Assert.DoesNotContain(Ssh, Denied(compiled));
        Assert.Contains(Home + "/src/new", List(compiled, "readwritePaths"));
        var change = Assert.Single(compiled.DeniedChanges);
        Assert.Null(change.Emitted);
        Assert.Contains("never denied", change.Why);
        Assert.Empty(SandboxRequestInvariants.Check(compiled, Run(TargetOs.Linux, disk)));
        Assert.Empty(disk.Refused(Denied(compiled)));

        // A read-only grant (an implicit one of the layout) the same.
        var ro = Compile(TargetOs.Linux, null).Request["filesystem"]!["readonlyPaths"]!.AsArray().Select(n => n!.GetValue<string>())
            .First(p => p.Length > 1 && !Linux().Present.Any(x => x.StartsWith(p, StringComparison.Ordinal)));
        var roDisk = Linux().Link(Ssh, ro);
        var roCompiled = Compile(TargetOs.Linux, roDisk);
        Assert.Contains(ro, List(roCompiled, "readonlyPaths"));
        Assert.DoesNotContain(ro, Denied(roCompiled));
        Assert.Contains("never denied", Assert.Single(roCompiled.DeniedChanges).Why);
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
