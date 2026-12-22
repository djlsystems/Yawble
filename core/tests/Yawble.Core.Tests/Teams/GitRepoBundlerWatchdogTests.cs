using Yawble.Core.Teams;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The no-progress watchdog and the cancel of <see cref="GitRepoBundler"/>, over a fake git and a fake clock:
/// no test starts a real program or waits in real time.
/// </summary>
public class GitRepoBundlerWatchdogTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeClock { public TimeSpan Now; }

    private abstract class TestChild(FakeClock clock) : IGitChild
    {
        public bool Killed;
        public bool Disposed;
        public abstract bool Ended { get; }
        public FakeClock Clock => clock;
        public bool HasExited => Killed || Ended;
        public virtual int ExitCode => 0;
        public virtual TimeSpan CpuTime => TimeSpan.Zero;
        public virtual long OutputChars => 0;
        public virtual string Stdout => "";
        public virtual string StderrTail => "";
        public int? Percent;
        public int? WritingPercent => Percent;

        public virtual bool WaitForExit(TimeSpan limit, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            clock.Now += limit;
            return HasExited;
        }

        public void KillTree() => Killed = true;
        public void Dispose() => Disposed = true;
    }

    /// <summary>A git that, at fake time t, has used cpu(t) and printed chars(t); it ends at exitAt (null: never).</summary>
    private sealed class FakeChild(FakeClock clock, Func<TimeSpan, TimeSpan> cpu, Func<TimeSpan, long> chars, TimeSpan? exitAt, int exitCode = 0, string stdout = "") : TestChild(clock)
    {
        public override bool Ended => exitAt is { } e && Clock.Now >= e;
        public override int ExitCode => exitCode;
        public override TimeSpan CpuTime => cpu(Clock.Now);
        public override long OutputChars => chars(Clock.Now);
        public override string Stdout => stdout;
        public override string StderrTail => exitCode == 0 ? "" : "fatal: boom";
    }
    private sealed class FakeStarter(FakeClock clock, Func<IReadOnlyList<string>, TestChild> make) : IGitChildStarter
    {
        public FakeClock Clock => clock;
        public readonly List<string[]> Started = [];
        public readonly List<TestChild> Children = [];

        public IGitChild Start(string? cwd, IReadOnlyList<string> args)
        {
            Started.Add([.. args]);
            var child = make(args);
            Children.Add(child);
            return child;
        }
    }

    private static GitRepoBundler Bundler(FakeClock clock, FakeStarter starter, List<string>? warnings = null) =>
        new(starter, TimeSpan.FromMinutes(2), () => clock.Now, TimeSpan.FromSeconds(10)) { Warn = warnings is null ? null : warnings.Add };

    private static FakeChild Idle(FakeClock clock, TimeSpan? exitAt = null) => new(clock, _ => TimeSpan.Zero, _ => 0, exitAt);

    private static FakeChild Quick(FakeClock clock, string stdout = "") => new(clock, _ => TimeSpan.Zero, _ => 0, TimeSpan.Zero, 0, stdout);

    private static GitProgressParser Parse(params string[] reads)
    {
        var p = new GitProgressParser();
        foreach (var r in reads) p.Feed(r.ToCharArray(), r.Length);
        return p;
    }

    [Fact]
    public void ThePercentIsReadFromCarriageReturnSeparatedProgress_SplitAcrossReads()
    {
        Assert.Null(Parse().Percent);
        Assert.Null(Parse("Counting objects: 90% (9/10)\r").Percent);
        Assert.Equal(7, Parse("Writing objects:   7% (7/100)\r").Percent);
        // The line is not complete until its carriage return arrives, and may be cut anywhere.
        var split = Parse("Writing objects:  12% (12/100)\rWriting obj", "ects:  3", "4% (34/100)");
        Assert.Equal(12, split.Percent);
        split.Feed("\r".ToCharArray(), 1);
        Assert.Equal(34, split.Percent);
        Assert.Equal(100, Parse("Writing objects: 100% (5/5), 1 KiB | 1 KiB/s, done.\n").Percent);
        Assert.Null(Parse("Writing objects: lots\r", "Writing objects: 250%\r").Percent);
    }

    [Fact]
    public void GitsPercentIsToldAsItChanges_ThenOnlyWhenItChanges()
    {
        var clock = new FakeClock();
        var told = new List<int>();
        var starter = new FakeStarter(clock, args =>
        {
            var c = new FakeChild(clock, _ => TimeSpan.Zero, t => (long)t.TotalSeconds, TimeSpan.FromSeconds(60), 0, "");
            if (args[0] == "bundle" && args[1] == "create") c.Percent = 30;
            return c;
        });
        var bundler = Bundler(clock, starter);

        bundler.Bundle("repo-path", "x.bundle", "repo", Ct, told.Add);

        Assert.Equal([30], told);
    }

    [Fact]
    public void AGitThatPrintsNothingIsStillStoppedWhateverPercentItHeld()
    {
        var clock = new FakeClock();
        var starter = new FakeStarter(clock, _ => new FakeChild(clock, _ => TimeSpan.Zero, _ => 0, null) { Percent = 50 });
        var bundler = Bundler(clock, starter);

        Assert.Throws<GitStalledException>(() => bundler.Bundle("repo-path", "x.bundle", "repo", Ct, _ => { }));
        Assert.True(clock.Now >= TimeSpan.FromMinutes(2) && clock.Now < TimeSpan.FromMinutes(2.5));
    }

    [Fact]
    public void ABundleThatShowsNoProgressForTheTimeoutIsKilledAndFailsWithTheContractText()
    {
        var clock = new FakeClock();
        var starter = new FakeStarter(clock, _ => Idle(clock));
        var warnings = new List<string>();
        var bundler = Bundler(clock, starter, warnings);

        var e = Assert.Throws<GitStalledException>(() => bundler.Bundle("repo-path", "x.bundle", "repo", Ct));

        Assert.Equal("git bundle for repository repo stopped responding (no progress for 2 minutes); the export was stopped and nothing was kept. This is a fault in Yawble and trying again will probably stop the same way: please report it with the core log.", e.Message);
        Assert.True(starter.Children[0].Killed);
        Assert.True(starter.Children[0].Disposed);
        var warning = Assert.Single(warnings);
        Assert.Contains("no progress", warning);
        Assert.Contains("repo", warning);
        Assert.True(clock.Now >= TimeSpan.FromMinutes(2) && clock.Now < TimeSpan.FromMinutes(2.5));
    }

    [Theory]
    [InlineData("bundle", "verify", "verify")]
    [InlineData("for-each-ref", "", "for-each-ref")]
    public void EachGitStepIsWatchedAndNamesItsOwnVerb(string first, string second, string verb)
    {
        var clock = new FakeClock();
        // The first steps end at once; the step under test stalls.
        var starter = new FakeStarter(clock, args => args[0] == first && (second == "" || args[1] == second) ? Idle(clock) : Quick(clock));
        var bundler = Bundler(clock, starter);

        var e = Assert.Throws<GitStalledException>(() => bundler.Bundle("p", "x.bundle", "docs", Ct));

        Assert.Equal($"git {verb} for repository docs stopped responding (no progress for 2 minutes); the export was stopped and nothing was kept. This is a fault in Yawble and trying again will probably stop the same way: please report it with the core log.", e.Message);
    }

    [Fact]
    public void ACloneThatStallsFailsAsAnImport()
    {
        var clock = new FakeClock();
        var starter = new FakeStarter(clock, args => args[0] == "clone" ? Idle(clock) : Quick(clock));
        var bundler = Bundler(clock, starter);
        var dest = Path.Combine(Path.GetTempPath(), "yawble-wd-" + Guid.NewGuid().ToString("N"), "repo");

        var e = Assert.Throws<GitStalledException>(() => bundler.Restore("x.bundle", dest, null, null, "repo", Ct));

        Assert.Equal("git clone for repository repo stopped responding (no progress for 2 minutes); the import was stopped and nothing was kept. This is a fault in Yawble and trying again will probably stop the same way: please report it with the core log.", e.Message);
        try { Directory.Delete(Path.GetDirectoryName(dest)!, true); } catch (IOException) { }
    }

    [Fact]
    public void OutputThatKeepsGrowingKeepsTheStepAlive()
    {
        var clock = new FakeClock();
        // Silent for 90 s at a time, never 2 minutes; it ends after 10 minutes of that.
        var starter = new FakeStarter(clock, args => args[0] == "bundle" && args[1] == "create"
            ? new FakeChild(clock, _ => TimeSpan.Zero, t => (long)(t.TotalSeconds / 90), TimeSpan.FromMinutes(10))
            : Quick(clock, "main " + new string('a', 40)));
        var bundler = Bundler(clock, starter);

        var info = bundler.Bundle("p", "x.bundle", "repo", Ct);

        Assert.False(starter.Children[0].Killed);
        Assert.Equal(new string('a', 40), info.Heads["main"]);
    }

    [Fact]
    public void ProcessorTimeThatKeepsGrowingKeepsTheStepAlive()
    {
        var clock = new FakeClock();
        var starter = new FakeStarter(clock, args => args[0] == "bundle" && args[1] == "create"
            ? new FakeChild(clock, t => TimeSpan.FromSeconds(t.TotalSeconds / 2), _ => 0, TimeSpan.FromMinutes(10))
            : Quick(clock));
        var bundler = Bundler(clock, starter);

        bundler.Bundle("p", "x.bundle", "repo", Ct);

        Assert.False(starter.Children[0].Killed);
    }

    [Fact]
    public void ABundleFileThatKeepsGrowingKeepsTheStepAlive()
    {
        var clock = new FakeClock();
        var dir = Path.Combine(Path.GetTempPath(), "yawble-wd-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "x.bundle");
        try
        {
            var starter = new FakeStarter(clock, args =>
            {
                if (args[0] != "bundle" || args[1] != "create") return Quick(clock);
                return new FileGrowingChild(clock, file, TimeSpan.FromMinutes(10));
            });
            var bundler = Bundler(clock, starter);

            bundler.Bundle(dir, file, "repo", Ct);

            Assert.False(starter.Children[0].Killed);
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>Writes one more byte to the bundle file on every look, as a bundle that is being written does.</summary>
    private sealed class FileGrowingChild(FakeClock clock, string file, TimeSpan exitAt) : TestChild(clock)
    {
        public override bool Ended => Clock.Now >= exitAt;
        public override bool WaitForExit(TimeSpan limit, CancellationToken ct)
        {
            File.AppendAllText(file, "x");
            return base.WaitForExit(limit, ct);
        }
    }

    [Fact]
    public void ACancelKillsTheChildAndStopsTheSteps()
    {
        var clock = new FakeClock();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var child = new CancellingChild(clock, cts);
        var starter = new FakeStarter(clock, _ => child);
        var bundler = Bundler(clock, starter);

        Assert.ThrowsAny<OperationCanceledException>(() => bundler.Bundle("p", "x.bundle", "repo", cts.Token));

        Assert.True(child.Killed);
        Assert.Single(starter.Children);
    }

    /// <summary>Cancels the run on its second look.</summary>
    private sealed class CancellingChild(FakeClock clock, CancellationTokenSource cts) : TestChild(clock)
    {
        public override bool Ended => false;
        private int _looks;
        public override bool WaitForExit(TimeSpan limit, CancellationToken ct)
        {
            if (++_looks == 2) cts.Cancel();
            return base.WaitForExit(limit, ct);
        }
    }

    [Fact]
    public void ACancelBeforeAnyStepStartsNoProgram()
    {
        var clock = new FakeClock();
        var starter = new FakeStarter(clock, _ => Quick(clock));
        var bundler = Bundler(clock, starter);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() => bundler.Bundle("p", "x.bundle", "repo", cts.Token));

        Assert.Empty(starter.Started);
    }

    [Fact]
    public void AFailingStepStillReportsGitsOwnReason()
    {
        var clock = new FakeClock();
        var starter = new FakeStarter(clock, _ => new FakeChild(clock, _ => TimeSpan.Zero, _ => 0, TimeSpan.Zero, 128));
        var bundler = Bundler(clock, starter);

        var e = Assert.Throws<InvalidOperationException>(() => bundler.Bundle("p", "x.bundle", "repo", Ct));

        Assert.Equal("git bundle failed: fatal: boom", e.Message);
    }
}



