using Microsoft.Win32.SafeHandles;
using Xunit;
using Yawble.Core.Launch;
using Yawble.Core.Sandboxing;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// Runs start below normal priority: each backend calls <see cref="IRunPriority.Lower"/> exactly once per spawn, on the
/// run's first process, on the Windows path (wxc-exec in its job, still suspended), the Linux path (after the process is
/// in its scope) and the macOS path (no scope). Fakes only: the priority, the process starter and the sandbox spawn are
/// fakes, so no program starts and no real priority changes.
/// </summary>
public class RunPriorityTests
{
    private sealed class FakePriority(List<string> log) : IRunPriority
    {
        public List<int> Lowered { get; } = [];

        public bool Lower(int pid)
        {
            Lowered.Add(pid);
            log.Add("lower " + pid);
            return true;
        }
    }

    /// <summary>Hands the backend's job setter a job and the pid, as the real starter does while wxc-exec is suspended.</summary>
    private sealed class FakeStarter(List<string> log) : WxcExecBackend.IWxcStarter
    {
        private int _pid = 7000;

        public ISandboxProcess Piped(string commandLine, Action<SafeFileHandle, int> onJob, string? desktop, string requestFile) => Start(onJob, "piped");

        public ISandboxProcess Pty(string commandLine, PtySize size, Action<SafeFileHandle, int> onJob, string? desktop, string requestFile) => Start(onJob, "pty");

        private FakeProcess Start(Action<SafeFileHandle, int> onJob, string how)
        {
            var pid = ++_pid;
            log.Add($"suspended {how} {pid}");
            onJob(new SafeFileHandle(IntPtr.Zero, ownsHandle: false), pid);
            log.Add($"resumed {pid}");
            return new FakeProcess(how == "pty" ? RunKind.Interactive : RunKind.Headless);
        }
    }

    [Fact]
    public void Windows_EachSpawn_LowersWxcExecOnce_WhileItIsStillSuspended()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "the wxc-exec backend runs only on Windows");
        var dir = Path.Combine(TestTemp.Root, "yawble-priority-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var exe = Path.Combine(dir, "wxc-exec.exe");
        File.WriteAllText(exe, ""); // never run: the fake starter starts nothing
        var log = new List<string>();
        var priority = new FakePriority(log);
        var backend = new WxcExecBackend(exe, Path.Combine(dir, "requests"), priority: priority) { Starter = new FakeStarter(log) };

        using (var headless = backend.Spawn("{}"))
            Assert.Equal(["suspended piped 7001", "lower 7001", "resumed 7001"], log);
        log.Clear();
        using (var pty = backend.SpawnWithPty("{}", PtySize.Default))
            Assert.Equal(["suspended pty 7002", "lower 7002", "resumed 7002"], log);
        Assert.Equal([7001, 7002], priority.Lowered);
    }

    [Fact]
    public void Windows_TheRunsProcessesAreListedFromItsJob()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "the wxc-exec backend runs only on Windows");
        var dir = Path.Combine(TestTemp.Root, "yawble-priority-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var exe = Path.Combine(dir, "wxc-exec.exe");
        File.WriteAllText(exe, "");
        var backend = new WxcExecBackend(exe, Path.Combine(dir, "requests"), priority: new FakePriority([])) { Starter = new FakeStarter([]) };
        using var run = backend.Spawn("{}");
        // The fake's job handle is not a job: the list is "not known", never a throw.
        Assert.Null(Assert.IsAssignableFrom<IRunProcessSource>(run).RunProcessIds());
    }

    private static (NativeSandboxBackend Backend, FakePriority Priority, List<string> Log, List<FakeProcess> Spawned) Native(RunScopes? scopes, List<string>? log = null)
    {
        log ??= [];
        var priority = new FakePriority(log);
        var spawned = new List<FakeProcess>();
        var backend = new NativeSandboxBackend(scopes, priority)
        {
            Spawner = (json, pty, size, session) =>
            {
                var p = new FakeProcess(pty ? RunKind.Interactive : RunKind.Headless);
                spawned.Add(p);
                log.Add("spawned " + p.Id);
                return p;
            },
        };
        return (backend, priority, log, spawned);
    }

    [Fact]
    public void Linux_EachSpawn_LowersTheSandboxsFirstProcessOnce_AfterItIsInItsScope()
    {
        var host = new RunScopesTests.FakeHost();
        var log = new List<string>();
        var scopes = new RunScopes(RunScopeOs.Linux, host, 4242);
        Assert.True(scopes.HasScopes);
        host.Commands.Clear();
        var originalAnswer = host.Answer;
        host.Answer = argv =>
        {
            if (argv[0] == "busctl") log.Add("attach " + argv[^1]);
            return originalAnswer(argv);
        };
        var (backend, priority, _, spawned) = Native(scopes, log);

        using var headless = backend.Spawn("{}");
        host.Holder = new(["0::/user.slice/yawble-run-4242-2.scope", ""]); // the next run's own holder
        using var pty = backend.SpawnWithPty("{}", PtySize.Default);
        var (a, b) = (spawned[0].Id, spawned[1].Id);
        Assert.Equal([$"spawned {a}", $"attach {a}", $"lower {a}", $"spawned {b}", $"attach {b}", $"lower {b}"], log);
        Assert.Equal([a, b], priority.Lowered);
        Assert.Equal(2, host.Holders.Count);
    }

    [Theory]
    [InlineData(RunScopeOs.MacOS)]
    [InlineData(RunScopeOs.Linux)] // Linux without a systemd user manager: no scope, the same one call
    public void MacOSAndLinuxWithoutScopes_EachSpawn_LowersTheFirstProcessOnce(RunScopeOs os)
    {
        var host = new RunScopesTests.FakeHost { Answer = _ => new(1, "", "") };
        var (backend, priority, log, spawned) = Native(new RunScopes(os, host, 4242));
        using (backend.Spawn("{}"))
            Assert.Equal([spawned[0].Id], priority.Lowered);
        using (backend.SpawnWithPty("{}", PtySize.Default))
            Assert.Equal([spawned[0].Id, spawned[1].Id], priority.Lowered);
        Assert.Empty(host.Holders);
        Assert.Equal(4, log.Count);
    }

    [Fact]
    public void ARunWhoseScopeCannotBeMade_IsNotSpawned_AndNotLowered()
    {
        var host = new RunScopesTests.FakeHost { Holder = new([], "no bus") };
        var (backend, priority, _, spawned) = Native(new RunScopes(RunScopeOs.Linux, host, 4242));
        Assert.Throws<SandboxStartException>(() => backend.Spawn("{}"));
        Assert.Empty(spawned);
        Assert.Empty(priority.Lowered);
    }

    [Fact]
    public void ARefusedLowering_StillStartsTheRun()
    {
        var refusing = new RefusingPriority();
        var backend = new NativeSandboxBackend(null, refusing) { Spawner = (_, pty, _, _) => new FakeProcess(RunKind.Headless) };
        using var run = backend.Spawn("{}");
        Assert.Equal(1, refusing.Calls);
    }

    private sealed class RefusingPriority : IRunPriority
    {
        public int Calls { get; private set; }

        public bool Lower(int pid)
        {
            Calls++;
            return false;
        }
    }

    [Fact]
    public void TheRuleIsBelowNormal_NicePlusTen()
    {
        Assert.Equal(10, RunPriority.Nice);
        Assert.Equal(0x00004000u, RunPriority.BelowNormalPriorityClass);
        Assert.IsType(OperatingSystem.IsWindows() ? typeof(WindowsRunPriority) : typeof(PosixRunPriority), RunPriority.ForThisHost);
    }
}
