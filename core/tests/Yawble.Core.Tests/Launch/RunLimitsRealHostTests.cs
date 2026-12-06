using System.Diagnostics;
using Xunit;
using Yawble.Core.Launch;
using Yawble.Core.Sandboxing;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// Run limits on a real Linux host with a systemd user manager: a small test program (a shell script this test writes
/// into its own temp folder) is put under a real run scope the way a sandbox is, then allocates or forks past the
/// limit; the scope's own events name the limit. Elsewhere (Windows, macOS, a Linux host without a user manager)
/// each test says why it is skipped.
/// </summary>
public class RunLimitsRealHostTests
{
    private static RunLimits Host()
    {
        if (!OperatingSystem.IsLinux()) Assert.Skip("the systemd run scope is Linux only");
        var limits = RunLimits.ForThisHost;
        if (limits.Mechanism != RunLimitMechanism.SystemdScope)
            Assert.Skip($"this host has no systemd user manager the core can use ({limits.Check()?.Message})");
        return limits;
    }

    private static Process StartScript(string body)
    {
        var folder = Directory.CreateTempSubdirectory("limits-").FullName;
        var script = Path.Combine(folder, "hog.sh");
        File.WriteAllText(script, body);
        var info = new ProcessStartInfo("/bin/sh") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add(script);
        return Process.Start(info)!;
    }

    [Fact]
    public void AProgramThatAllocatesPastMemoryMax_IsStoppedByTheMemoryLimit()
    {
        var limits = Host();
        using var session = limits.Begin(new ComputeLimits(600, 3600, 64, null, null));
        using var hog = StartScript("x=$(head -c 400000000 /dev/zero | tr '\\0' a)\necho ${#x}\n");
        session.Attach(hog.Id);
        Assert.True(hog.WaitForExit(TimeSpan.FromSeconds(60)), "the program was not stopped within 60 s");
        var exit = session.Finish(new SandboxExit(hog.ExitCode, false));
        Assert.Equal("stopped: memory limit (64 MB)", exit.Limit?.Reason);
    }

    [Fact]
    public void AProgramThatForksPastTasksMax_IsStoppedByTheProcessLimit()
    {
        var limits = Host();
        using var session = limits.Begin(new ComputeLimits(600, 3600, null, null, 8));
        using var hog = StartScript("i=0\nwhile [ $i -lt 20 ]; do sleep 60 & i=$((i+1)); done\nwait\n");
        try
        {
            session.Attach(hog.Id);
            var name = Assert.IsType<ScopeSession>(session).Unit;
            var unit = "/sys/fs/cgroup" + new SystemRunLimitHost().Run(["systemctl", "--user", "show", "--property=ControlGroup", "--value", name]).Stdout.Trim();
            Assert.Contains(hog.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), File.ReadAllText(Path.Combine(unit, "cgroup.procs")).Split('\n'));
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (RunLimits.EventCount(File.ReadAllText(Path.Combine(unit, "pids.events")), "max") == 0 && DateTime.UtcNow < deadline)
                Thread.Sleep(100);
            Assert.True(RunLimits.EventCount(File.ReadAllText(Path.Combine(unit, "pids.events")), "max") > 0, "no fork was refused within 30 s");
            // The run ends (here the test ends it, as a failed CLI would); a failed run past a refused fork is a process-limit stop.
            hog.Kill(entireProcessTree: true);
            hog.WaitForExit();
            Assert.Equal("stopped: process limit (8)", session.Finish(new SandboxExit(137, false)).Limit?.Reason);
        }
        finally
        {
            if (!hog.HasExited) hog.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public void AProgramWithinItsLimits_EndsWithNoLimit_AndItsScopeGoes()
    {
        var limits = Host();
        var session = limits.Begin(new ComputeLimits(600, 3600, 256, 50, 32));
        using var ok = StartScript("echo fine\n");
        session.Attach(ok.Id);
        Assert.True(ok.WaitForExit(TimeSpan.FromSeconds(30)));
        Assert.Null(session.Finish(new SandboxExit(ok.ExitCode, false)).Limit);
        session.Dispose();
        var unit = Assert.IsType<ScopeSession>(session).Unit;
        var state = new SystemRunLimitHost().Run(["systemctl", "--user", "show", "--property=LoadState", "--value", unit]).Stdout.Trim();
        Assert.Equal("not-found", state);
    }
}
