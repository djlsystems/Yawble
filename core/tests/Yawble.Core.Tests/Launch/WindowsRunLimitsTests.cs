using Yawble.Core.Bus;
using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Xunit;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// The Windows run limits on a job, with the job calls faked (<see cref="FakeComputeLimits"/>): each limit set from the
/// compute block (null = that limit off), the memory and process-count hits mapped to their exact reasons and the tree
/// killed, CPU only a throttle, and the launcher spawning through a backend's <see cref="IRunLimitedBackend.WithLimits"/>.
/// </summary>
public class WindowsRunLimitsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The job calls, recorded; the job's messages are queued by the test.</summary>
    private sealed class FakeComputeLimits : IComputeLimits
    {
        public List<(ulong? Memory, uint? Processes)> LimitCalls { get; } = [];
        public List<uint?> CpuCalls { get; } = [];
        public Queue<JobLimitMessage> Messages { get; } = new();
        public bool Disposed { get; private set; }

        public void SetLimits(ulong? jobMemoryBytes, uint? activeProcesses) => LimitCalls.Add((jobMemoryBytes, activeProcesses));

        public void SetCpuRateHardCap(uint? cpuRate) => CpuCalls.Add(cpuRate);

        public JobLimitMessage? NextMessage() => Messages.Count > 0 ? Messages.Dequeue() : null;

        public void Dispose() => Disposed = true;
    }

    private static ComputeLimits Compute(int? memoryMb = null, int? cpuPercent = null, int? maxProcesses = null) =>
        new(600, 3600, memoryMb, cpuPercent, maxProcesses);

    [Fact]
    public void EachLimitIsSetFromTheComputeBlock()
    {
        var job = new FakeComputeLimits();
        WindowsRunLimits.Apply(job, Compute(memoryMb: 512, cpuPercent: 25, maxProcesses: 64));
        Assert.Equal([(512UL * 1024 * 1024, (uint?)64)], job.LimitCalls);
        Assert.Equal([(uint?)2500], job.CpuCalls); // 1/100 of a percent of all processors
    }

    [Theory]
    [InlineData(null, 25, 64)]
    [InlineData(512, null, 64)]
    [InlineData(512, 25, null)]
    [InlineData(null, null, null)]
    public void ANullFieldSetsNoLimitAndLeavesTheOthers(int? memoryMb, int? cpuPercent, int? maxProcesses)
    {
        var job = new FakeComputeLimits();
        WindowsRunLimits.Apply(job, Compute(memoryMb, cpuPercent, maxProcesses));
        var (memory, processes) = Assert.Single(job.LimitCalls);
        Assert.Equal(memoryMb is { } mb ? (ulong)mb * 1024 * 1024 : null, memory);
        Assert.Equal(maxProcesses is { } n ? (uint)n : null, processes);
        Assert.Equal(cpuPercent is { } pct ? (uint)pct * 100 : null, Assert.Single(job.CpuCalls));
    }

    [Fact]
    public void NoComputeBlockSetsNoLimit()
    {
        var job = new FakeComputeLimits();
        WindowsRunLimits.Apply(job, null);
        Assert.Equal([((ulong?)null, (uint?)null)], job.LimitCalls);
        Assert.Equal([(uint?)null], job.CpuCalls);
    }

    [Theory]
    [InlineData(100, 10000u)]
    [InlineData(1, 100u)]
    public void TheCpuCapIsInHundredthsOfAPercent(int cpuPercent, uint rate)
    {
        var job = new FakeComputeLimits();
        WindowsRunLimits.Apply(job, Compute(cpuPercent: cpuPercent));
        Assert.Equal([(uint?)rate], job.CpuCalls);
    }

    [Fact]
    public void AMemoryHitIsTheMemoryLimitWithItsExactReason()
    {
        var job = new FakeComputeLimits();
        var limits = WindowsRunLimits.Apply(job, Compute(memoryMb: 512, maxProcesses: 64));
        Assert.Null(limits.Poll());
        job.Messages.Enqueue(JobLimitMessage.JobMemoryLimit);
        var hit = limits.Poll();
        Assert.Equal(new SandboxLimitHit(SandboxLimitKind.Memory, 512), hit);
        Assert.Equal("stopped: memory limit (512 MB)", hit!.Value.Reason);
    }

    [Fact]
    public void AProcessHitIsTheProcessLimitWithItsExactReason()
    {
        var job = new FakeComputeLimits();
        var limits = WindowsRunLimits.Apply(job, Compute(memoryMb: 512, maxProcesses: 64));
        job.Messages.Enqueue(JobLimitMessage.ActiveProcessLimit);
        var hit = limits.Poll();
        Assert.Equal(new SandboxLimitHit(SandboxLimitKind.Processes, 64), hit);
        Assert.Equal("stopped: process limit (64)", hit!.Value.Reason);
    }

    [Fact]
    public void TheFirstHitStaysAndEveryMessageIsRead()
    {
        var job = new FakeComputeLimits();
        var limits = WindowsRunLimits.Apply(job, Compute(memoryMb: 512, maxProcesses: 64));
        job.Messages.Enqueue(JobLimitMessage.ActiveProcessLimit);
        job.Messages.Enqueue(JobLimitMessage.JobMemoryLimit);
        job.Messages.Enqueue(JobLimitMessage.ActiveProcessLimit);
        Assert.Equal(SandboxLimitKind.Processes, limits.Poll()!.Value.Kind);
        Assert.Empty(job.Messages);
        job.Messages.Enqueue(JobLimitMessage.JobMemoryLimit);
        Assert.Equal(SandboxLimitKind.Processes, limits.Poll()!.Value.Kind);
    }

    [Fact]
    public void AMessageForALimitThatIsOffIsNoHit()
    {
        var job = new FakeComputeLimits();
        var limits = WindowsRunLimits.Apply(job, Compute(cpuPercent: 25));
        job.Messages.Enqueue(JobLimitMessage.JobMemoryLimit);
        job.Messages.Enqueue(JobLimitMessage.ActiveProcessLimit);
        Assert.Null(limits.Poll());
    }

    [Fact]
    public void TheReasonsAreExact()
    {
        Assert.Equal("stopped: memory limit (512 MB)", new SandboxLimitHit(SandboxLimitKind.Memory, 512).Reason);
        Assert.Equal("stopped: CPU limit (25%)", new SandboxLimitHit(SandboxLimitKind.Cpu, 25).Reason);
        Assert.Equal("stopped: process limit (64)", new SandboxLimitHit(SandboxLimitKind.Processes, 64).Reason);
        Assert.Equal("stopped: disk quota (2048 MB)", new SandboxLimitHit(SandboxLimitKind.Disk, 2048).Reason);
    }

    [Fact]
    public void ARunThatHitsAMemoryLimitIsKilledAndItsExitCarriesTheHit()
    {
        var job = new FakeComputeLimits();
        var inner = new FakeProcess(RunKind.Headless);
        using var run = new LimitedSandboxProcess(inner, WindowsRunLimits.Apply(job, Compute(memoryMb: 300)));
        Assert.Null(run.TryWait());
        Assert.Equal(0, inner.KillCalls);

        job.Messages.Enqueue(JobLimitMessage.JobMemoryLimit);
        Assert.Null(run.TryWait()); // the kill is asked for; the exit is seen on the next poll
        Assert.Equal(1, inner.KillCalls);
        var exit = run.TryWait();
        Assert.NotNull(exit);
        Assert.Equal(new SandboxLimitHit(SandboxLimitKind.Memory, 300), exit!.Value.Limit);
        Assert.Equal("stopped: memory limit (300 MB)", exit.Value.Limit!.Value.Reason);
        Assert.False(exit.Value.TimedOut);
        Assert.Equal(1, inner.KillCalls);
    }

    [Fact]
    public void ARunThatHitsTheProcessLimitIsKilledAndItsExitCarriesTheHit()
    {
        var job = new FakeComputeLimits();
        var inner = new FakeProcess(RunKind.Interactive);
        using var run = new LimitedSandboxProcess(inner, WindowsRunLimits.Apply(job, Compute(maxProcesses: 8)));
        job.Messages.Enqueue(JobLimitMessage.ActiveProcessLimit);
        Assert.Null(run.TryWait());
        Assert.Equal(1, inner.KillCalls);
        Assert.Equal("stopped: process limit (8)", run.TryWait()!.Value.Limit!.Value.Reason);
    }

    [Fact]
    public void AHitPostedJustBeforeTheRunEndedOnItsOwnIsOnThatExit()
    {
        var job = new FakeComputeLimits();
        var inner = new FakeProcess(RunKind.Headless);
        using var run = new LimitedSandboxProcess(inner, WindowsRunLimits.Apply(job, Compute(memoryMb: 300)));
        job.Messages.Enqueue(JobLimitMessage.JobMemoryLimit);
        inner.Exit(1);
        Assert.Equal(new SandboxExit(1, false, new SandboxLimitHit(SandboxLimitKind.Memory, 300)), run.TryWait());
        Assert.Equal(0, inner.KillCalls);
    }

    [Fact]
    public void ACpuCappedRunIsNeverStoppedForItAndEndsAsItsOwnExit()
    {
        var job = new FakeComputeLimits();
        var inner = new FakeProcess(RunKind.Headless);
        using var run = new LimitedSandboxProcess(inner, WindowsRunLimits.Apply(job, Compute(cpuPercent: 10)));
        for (var i = 0; i < 3; i++) Assert.Null(run.TryWait());
        inner.Exit(0);
        Assert.Equal(new SandboxExit(0, false), run.TryWait());
        Assert.Equal(0, inner.KillCalls);
        Assert.Equal([(uint?)1000], job.CpuCalls);
    }

    [Fact]
    public void ARunWithNoHitEndsWithNoLimitAndATimeoutStaysATimeout()
    {
        var job = new FakeComputeLimits();
        var inner = new FakeProcess(RunKind.Headless);
        using var run = new LimitedSandboxProcess(inner, WindowsRunLimits.Apply(job, Compute(memoryMb: 300, maxProcesses: 8)));
        run.KillForTimeout();
        Assert.Equal(new SandboxExit(-1, true), run.TryWait());
        Assert.Equal(1, inner.TimeoutKillCalls);
    }

    [Fact]
    public void DisposingTheRunReleasesTheJobCalls()
    {
        var job = new FakeComputeLimits();
        var run = new LimitedSandboxProcess(new FakeProcess(RunKind.Headless), WindowsRunLimits.Apply(job, Compute()));
        run.Dispose();
        Assert.True(job.Disposed);
    }

    [Fact]
    public void TheWindowsBackendWithLimitsIsTheSameWxcExecForBothSpawns()
    {
        var dir = Path.Combine(TestTemp.Root, "yawble-windowsrunlimits-" + Guid.NewGuid().ToString("N")[..8]);
        var backend = new WxcExecBackend(Path.Combine(dir, "missing", "wxc-exec.exe"), dir);
        var limited = Assert.IsAssignableFrom<IRunLimitedBackend>(backend).WithLimits(Compute(memoryMb: 300));
        Assert.Equal("wxc-exec", limited.Name);
        Assert.True(limited.ExecutorReportsOnStderr);
        // Both spawns reach wxc-exec's own start (its missing-executable refusal), headless and on a ConPTY.
        Assert.Equal(4, Assert.Throws<SandboxStartException>(() => limited.Spawn("{}")).Status);
        if (OperatingSystem.IsWindows())
            Assert.Equal(4, Assert.Throws<SandboxStartException>(() => limited.SpawnWithPty("{}", PtySize.Default)).Status);
    }

    /// <summary>A scripted backend that takes the compute block through WithLimits, as the Windows backend does.</summary>
    private sealed class ComputeRecordingBackend : ISandboxBackend, IRunLimitedBackend
    {
        public ScriptedBackend Inner { get; } = new() { Script = (_, p) => { p.Exit(0); return Task.CompletedTask; } };
        public List<ComputeLimits> Computes { get; } = [];
        public int PlainSpawns { get; private set; }
        public string Name => "fake";

        public ISandboxProcess Spawn(string requestJson)
        {
            PlainSpawns++;
            return Inner.Spawn(requestJson);
        }

        public ISandboxProcess SpawnWithPty(string requestJson, PtySize size)
        {
            PlainSpawns++;
            return Inner.SpawnWithPty(requestJson, size);
        }

        public ISandboxBackend WithLimits(ComputeLimits compute)
        {
            lock (Computes) Computes.Add(compute);
            return Inner;
        }
    }

    [Fact]
    public async Task TheLauncherGivesTheCompiledComputeBlockToABackendThatEnforcesIt()
    {
        var backend = new ComputeRecordingBackend();
        await using var kit = await LaunchKit.StartAsync(realBackend: backend, runTrees: _ => null);
        new PolicyStore(kit.Db.ConnectionString, canonicalize: HostPathCanonicalizer.Canonicalize).SaveGlobal(GlobalPolicy.Default with
        {
            Network = new NetworkPolicy([]),
            Compute = new ComputePolicy(60, 120, MemoryMb: 512, CpuPercent: 25, MaxProcesses: 64),
            App = new AppPolicy(4, "default"),
        });
        await kit.Bus.PersonTellAsync("alpha", "dev1", "build it", ct: Ct);
        var outcome = await kit.OutcomeAsync("dev1");
        Assert.Equal(MessageTypes.Completed, outcome.Type);
        var compute = Assert.Single(backend.Computes);
        Assert.Equal(new ComputeLimits(60, 120, 512, 25, 64), compute);
        Assert.Equal(0, backend.PlainSpawns);
    }
}
